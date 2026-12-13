// Google の 3D タイル用（Cesium for Unity の opaqueMaterial に使う）。
// 写真から作ったタイルなので光は当てず、色のテクスチャをそのまま出す（KHR_materials_unlit と同じ見え方）。
// 地図は地球全体なので、ELF-MN1 の箱（MapsViewer が _SrdMapsWorldToBox で渡す）の外は捨てる。
// 箱の外を残すと、画面のずっと奥まで地面が続いて二重に見える。
Shader "SRDMaps/ClippedTile"
{
    Properties
    {
        _baseColorTexture ("Base Color", 2D) = "white" {}
        _baseColorFactor ("Base Color Factor", Color) = (1,1,1,1)
        _Shade ("Shade from geometry (untextured PLATEAU buildings)", Float) = 0
        _baseColorTextureCoordinateIndex ("UV Index", Float) = 0
        _baseColorTextureRotation ("UV Rotation (sin, cos)", Vector) = (0,1,0,0)
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" }
        Pass
        {
            Name "Unlit"
            Tags { "LightMode"="UniversalForward" }
            Cull Back
            ZWrite On
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_baseColorTexture); SAMPLER(sampler_baseColorTexture);
            CBUFFER_START(UnityPerMaterial)
                float4 _baseColorTexture_ST;
                float4 _baseColorFactor;
                float _Shade;
                float _baseColorTextureCoordinateIndex;
                float4 _baseColorTextureRotation;
            CBUFFER_END

            float4x4 _SrdMapsWorldToBox;
            float4 _SrdMapsBoxMin;
            float4 _SrdMapsBoxMax;
            float _SrdMapsClipOn;
            float4 _SrdMapsScreenPlane;   // xyz: 画面の奥向きの法線（world）、w: -dot(法線, 画面の中心)。手前の限界は _SrdMapsScreenLimit
            float _SrdMapsScreenLimit;
            float4 _SrdMapsTint;   // xyz: 色の掛け算、w: 明るさの足し算（コントラストを下げて二重を目立ちにくくする）

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv0 : TEXCOORD0;
                float2 uv1 : TEXCOORD1;
                float2 uv2 : TEXCOORD2;
                float2 uv3 : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.positionWS = TransformObjectToWorld(v.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                int i = (int)round(_baseColorTextureCoordinateIndex);
                float2 uv = i == 1 ? v.uv1 : (i == 2 ? v.uv2 : (i == 3 ? v.uv3 : v.uv0));
                // KHR_texture_transform: 拡大 → 回転 → ずらし
                uv *= _baseColorTexture_ST.xy;
                float s = _baseColorTextureRotation.x, c = _baseColorTextureRotation.y;
                uv = float2(c * uv.x + s * uv.y, -s * uv.x + c * uv.y);
                o.uv = uv + _baseColorTexture_ST.zw;
                return o;
            }

            half4 frag(Varyings i) : SV_Target
            {
                if (_SrdMapsClipOn > 0.5)
                {
                    float3 p = mul(_SrdMapsWorldToBox, float4(i.positionWS, 1)).xyz;
                    if (any(p < _SrdMapsBoxMin.xyz) || any(p > _SrdMapsBoxMax.xyz)) discard;
                    // 画面より手前へ出すぎる所も消す（箱の手前の面ではなく、画面からの距離で切る）
                    if (dot(_SrdMapsScreenPlane.xyz, i.positionWS) + _SrdMapsScreenPlane.w < -_SrdMapsScreenLimit) discard;
                }
                half4 col = SAMPLE_TEXTURE2D(_baseColorTexture, sampler_baseColorTexture, i.uv) * _baseColorFactor;
                if (_Shade > 0)
                {
                    // 写真の無い建物: 面の向きで明るさを変えて形を見せる（光は左上手前から）
                    float3 n = normalize(cross(ddy(i.positionWS), ddx(i.positionWS)));
                    col.rgb *= lerp(1, 0.62 + 0.38 * abs(dot(n, normalize(float3(-0.4, 0.8, -0.45)))), _Shade);
                }
                float3 tint = _SrdMapsTint.w == 0 && all(_SrdMapsTint.xyz == 0) ? float3(1,1,1) : _SrdMapsTint.xyz;
                col.rgb = col.rgb * tint + _SrdMapsTint.w;
                return half4(col.rgb, 1);
            }
            ENDHLSL
        }
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ZWrite On
            ColorMask R
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            float4x4 _SrdMapsWorldToBox;
            float4 _SrdMapsBoxMin;
            float4 _SrdMapsBoxMax;
            float _SrdMapsClipOn;
            float4 _SrdMapsScreenPlane;   // xyz: 画面の奥向きの法線（world）、w: -dot(法線, 画面の中心)。手前の限界は _SrdMapsScreenLimit
            float _SrdMapsScreenLimit;
            struct A { float4 positionOS : POSITION; };
            struct V { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; };
            V vert(A v) { V o; o.positionWS = TransformObjectToWorld(v.positionOS.xyz); o.positionCS = TransformWorldToHClip(o.positionWS); return o; }
            half frag(V i) : SV_Target
            {
                if (_SrdMapsClipOn > 0.5)
                {
                    float3 p = mul(_SrdMapsWorldToBox, float4(i.positionWS, 1)).xyz;
                    if (any(p < _SrdMapsBoxMin.xyz) || any(p > _SrdMapsBoxMax.xyz)) discard;
                    // 画面より手前へ出すぎる所も消す（箱の手前の面ではなく、画面からの距離で切る）
                    if (dot(_SrdMapsScreenPlane.xyz, i.positionWS) + _SrdMapsScreenPlane.w < -_SrdMapsScreenLimit) discard;
                }
                return 0;
            }
            ENDHLSL
        }
    }
}
