// 深度で凹凸をつけた板。頂点を画面の法線方向（物体の z、+ が奥）へ動かす。
// _DepthTex（R、0=奥 1=手前）→ z = lerp(_Far, -_Near, d) + _Shift [m]
// 深度の段差が大きい所（輪郭）の引き伸ばされた三角形は _EdgeCut より急なら少し暗くして目立たせない。
Shader "SRDDepth/DepthSurface"
{
    Properties
    {
        _MainTex ("Color", 2D) = "black" {}
        _DepthTex ("Depth", 2D) = "black" {}
        _Near ("Near [m]", Float) = 0.015
        _Far ("Far [m]", Float) = 0.03
        _Shift ("Shift [m]", Float) = 0
        _EdgeCut ("Edge cut", Float) = 0.12
        _Size ("Size [m]", Vector) = (0.068, 0.12, 0, 0)
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" }
        Pass
        {
            Tags { "LightMode"="SRPDefaultUnlit" }
            Cull Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            TEXTURE2D(_MainTex); SAMPLER(sampler_MainTex);
            TEXTURE2D(_DepthTex); SAMPLER(sampler_DepthTex);
            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float4 _DepthTex_TexelSize;
                float _Near, _Far, _Shift, _EdgeCut;
                float4 _Size;
            CBUFFER_END
            struct A { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };
            struct V { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; float edge : TEXCOORD1; };
            float D(float2 uv) { return SAMPLE_TEXTURE2D_LOD(_DepthTex, sampler_DepthTex, uv, 0).r; }
            V vert(A v)
            {
                V o;
                float2 uv = v.uv;
                float d = D(uv);
                float2 t = _DepthTex_TexelSize.xy * 2;
                float g = max(abs(D(uv + float2(t.x, 0)) - D(uv - float2(t.x, 0))), abs(D(uv + float2(0, t.y)) - D(uv - float2(0, t.y))));
                float3 p = float3((uv.x - 0.5) * _Size.x, (uv.y - 0.5) * _Size.y, lerp(_Far, -_Near, d) + _Shift);
                o.positionCS = TransformObjectToHClip(p);
                o.uv = uv;
                o.edge = saturate((g - _EdgeCut) * 6);
                return o;
            }
            half4 frag(V i) : SV_Target
            {
                half3 c = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv).rgb;
                return half4(c * (1 - 0.35 * i.edge), 1);
            }
            ENDHLSL
        }
    }
}
