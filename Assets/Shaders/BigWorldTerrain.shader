// BigWorld terrain: world-space tiled grass/rock/sand/snow/dirt blended
// by vertex colour (r rock, g sand, b snow, a dirt) from BigWorld.cs.
Shader "Custom/BigWorldTerrain"
{
    Properties
    {
        _GrassTex ("Grass", 2D) = "white" {}
        _RockTex ("Rock", 2D) = "gray" {}
        _SandTex ("Sand", 2D) = "white" {}
        _DirtTex ("Dirt", 2D) = "white" {}
        _GrassTint ("Grass tint", Color) = (0.80,0.86,0.78,1)
        _RockTint ("Rock tint", Color) = (0.62,0.58,0.52,1)
        _SandTint ("Sand tint", Color) = (1.12,1.02,0.80,1)
        _DirtTint ("Dirt tint", Color) = (0.82,0.72,0.58,1)
        _SnowColor ("Snow", Color) = (0.92,0.94,0.97,1)
        _Tile ("Metres per tile", Float) = 8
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
            float3 worldPos;
            float4 color : COLOR;
        };
        sampler2D _GrassTex, _RockTex, _SandTex, _DirtTex;
        fixed4 _GrassTint, _RockTint, _SandTint, _DirtTint, _SnowColor;
        float _Tile;
        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            float2 uv = IN.worldPos.xz / _Tile;
            // large-scale variation breaks up tiling
            fixed macro = tex2D(_GrassTex, IN.worldPos.xz * 0.0037).g;
            fixed3 grass = tex2D(_GrassTex, uv).rgb * _GrassTint.rgb * lerp(0.78, 1.18, macro);
            fixed3 rock = tex2D(_RockTex, uv * 0.5).rgb * _RockTint.rgb;
            fixed3 sand = tex2D(_SandTex, uv).rgb * _SandTint.rgb;
            fixed3 dirt = tex2D(_DirtTex, uv * 1.3).rgb * _DirtTint.rgb;
            fixed4 w = IN.color;
            fixed3 c = lerp(grass, dirt, w.a);
            c = lerp(c, sand, w.g);
            c = lerp(c, rock, w.r);
            c = lerp(c, _SnowColor.rgb, w.b);
            o.Albedo = c;
            o.Metallic = 0;
            o.Smoothness = 0.04 + 0.25 * w.b;
            o.Alpha = 1;
        }
        ENDCG
    }
    FallBack "Diffuse"
}
