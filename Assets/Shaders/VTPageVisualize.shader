Shader "Clipmap/VT/PageVisualize"
{
    Properties
    {
        _OverlayAlpha ("Overlay Alpha", Range(0, 1)) = 0.5
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry-100"
        }

        Pass
        {
            Name "VTPageVisualize"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            // ─── 全局参数（由 ClipmapVirtualTexture.cs 设置）───
            float _VTMipCount;
            float _VTPagePerLayer;
            float _VTVirtualSize;
            float _VTTerrainSize;   // 地形世界空间大小（米），与 C# 端 terrainSize 一致
            float4 _VTTerrainMin;   // 地形世界空间最小点 (x, y, z, 0)
            float4 _ClipmapLayerRectArray[9];
            float4 _ClipmapLayerUVSTArray[9];

            CBUFFER_START(UnityPerMaterial)
                float _OverlayAlpha;
            CBUFFER_END

            // VT Page 可视化颜色
            static const float3 VT_MIP_COLORS[9] = {
                float3(1.0, 0.0, 0.0),   // Mip 0 - 红
                float3(0.0, 1.0, 0.0),   // Mip 1 - 绿
                float3(0.0, 0.5, 1.0),   // Mip 2 - 蓝
                float3(1.0, 1.0, 0.0),   // Mip 3 - 黄
                float3(1.0, 0.5, 0.0),   // Mip 4 - 橙
                float3(1.0, 0.0, 1.0),   // Mip 5 - 品红
                float3(0.0, 1.0, 1.0),   // Mip 6 - 青
                float3(0.5, 0.0, 0.5),   // Mip 7 - 紫
                float3(0.5, 0.5, 0.5),   // Mip 8 - 灰
            };

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 terrainUV : TEXCOORD0;
                float3 worldPos : TEXCOORD1;
            };

            Varyings vert(Attributes input)
            {
                Varyings output;

                float3 worldPos = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(worldPos);
                // 使用 GetAbsolutePositionWS 获取绝对世界坐标，
                // 因为 URP 的 Camera Relative Rendering 会使 TransformObjectToWorld
                // 返回相对于相机的坐标，而我们需要绝对坐标来计算 terrainUV
                output.worldPos = GetAbsolutePositionWS(worldPos);

                // Unity Terrain 的 UV 就是 [0,1] 范围的地形 UV
                output.terrainUV = input.uv;

                return output;
            }

            half4 frag(Varyings input) : SV_Target
            {
                // 使用世界坐标计算 terrainUV，与 C# 端 CollectDirtyPages 保持一致
                float2 terrainUV = saturate(float2(
                    (input.worldPos.x - _VTTerrainMin.x) / _VTTerrainSize,
                    (input.worldPos.z - _VTTerrainMin.z) / _VTTerrainSize));
                float2 pixelCoord = terrainUV * _VTVirtualSize;
                int mipCount = (int)_VTMipCount;

                // 从最精细的 mip 开始查找当前像素属于哪个 layer
                int selectedMip = mipCount - 1;
                for (int m = 0; m < mipCount; m++)
                {
                    float4 rect = _ClipmapLayerRectArray[m];
                    if (pixelCoord.x >= rect.x && pixelCoord.x < rect.z &&
                        pixelCoord.y >= rect.y && pixelCoord.y < rect.w)
                    {
                        selectedMip = m;
                        break;
                    }
                }

                // 计算该 mip 下的 page 局部 UV
                float4 uvst = _ClipmapLayerUVSTArray[selectedMip];
                float2 indirectUV = pixelCoord * uvst.x + float2(uvst.z, uvst.w);
                float2 pageUV = frac(indirectUV);

                // 计算 page 边界线（抗锯齿）
                float2 pageDeriv = fwidth(pageUV);
                float borderWidth = 2.0;
                float2 borderAA = smoothstep(pageDeriv * borderWidth, pageDeriv * (borderWidth + 1.0), pageUV) *
                                  smoothstep(pageDeriv * borderWidth, pageDeriv * (borderWidth + 1.0), 1.0 - pageUV);
                float borderMask = 1.0 - min(borderAA.x, borderAA.y);

                // 根据 page 的整数索引生成伪随机颜色，区分不同世界空间的 page
                float2 pageIndex = floor(indirectUV);
                // 使用简单哈希函数为每个 page 生成独特颜色
                float h1 = frac(sin(dot(pageIndex, float2(127.1, 311.7))) * 43758.5453);
                float h2 = frac(sin(dot(pageIndex, float2(269.5, 183.3))) * 76543.2109);
                float h3 = frac(sin(dot(pageIndex, float2(419.2, 371.9))) * 29816.7531);
                float3 pageColor = float3(h1, h2, h3);
                // 提高饱和度：将颜色推离灰色中心
                pageColor = normalize(pageColor - 0.5) * 0.5 + 0.5;

                float3 mipColor = VT_MIP_COLORS[clamp(selectedMip, 0, 8)];

                // 基础：mip 颜色 + page 随机颜色叠加混合
                float3 result = lerp(mipColor, pageColor, 0.45) * 0.8 + float3(0.1, 0.1, 0.1);

                // 边界线用白色高亮
                result = lerp(result, float3(1, 1, 1), borderMask * 0.9);

                return half4(result, 1.0);
            }
            ENDHLSL
        }
    }

    FallBack Off
}
