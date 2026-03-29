Shader "Clipmap/TerrainLit"
{
    Properties
    {
        // 高度图纹理（R16 或 R32F 格式，存储归一化高度值）
        _HeightMap ("Height Map", 2D) = "black" {}
        // 地形最大高度（世界单位）
        _HeightScale ("Height Scale", Float) = 100.0
        // 地形大小（世界单位，正方形边长）
        _TerrainSize ("Terrain Size", Float) = 1024.0

        // 法线计算用的纹素偏移
        _NormalStrength ("Normal Strength", Float) = 1.0

        // 基础颜色（低处）
        _BaseColor ("Base Color (Low)", Color) = (0.2, 0.5, 0.1, 1.0)
        // 高处颜色
        _HighColor ("High Color", Color) = (0.6, 0.55, 0.4, 1.0)
        // 颜色过渡高度范围
        _ColorBlendLow ("Color Blend Low Height", Float) = 0.2
        _ColorBlendHigh ("Color Blend High Height", Float) = 0.7

        // 线框调试模式
        [Toggle] _Wireframe ("Show Wireframe", Float) = 0
        _WireColor ("Wire Color", Color) = (0, 0, 0, 1)
        _WireWidth ("Wire Width", Float) = 1.0

        // LOD 层级调试颜色
        [Toggle] _ShowLODColors ("Show LOD Colors", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Geometry"
        }

        Pass
        {
            Name "ClipmapTerrainForward"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _SHADOWS_SOFT

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            // ─── 属性 ───
            TEXTURE2D(_HeightMap);
            SAMPLER(sampler_HeightMap);

            // ─── VT Page 可视化全局参数 ───
            float _ShowVTPages;
            float _VTMipCount;
            float _VTPagePerLayer;
            float _VTVirtualSize;
            float4 _ClipmapLayerRectArray[9]; // 每层的像素空间矩形 (minPX, minPY, maxPX, maxPY)
            float4 _ClipmapLayerUVSTArray[9]; // 每层的 UV 变换参数

            // VT Page 可视化颜色（与 C# 端 MIP_COLORS 对应）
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

            CBUFFER_START(UnityPerMaterial)
                float4 _HeightMap_TexelSize; // (1/width, 1/height, width, height)
                float _HeightScale;
                float _TerrainSize;
                float _NormalStrength;
                float4 _BaseColor;
                float4 _HighColor;
                float _ColorBlendLow;
                float _ColorBlendHigh;
                float _Wireframe;
                float4 _WireColor;
                float _WireWidth;
                float _ShowLODColors;
            CBUFFER_END

            // ─── 每层级参数（通过 MaterialPropertyBlock 设置）───
            // 当前层级的缩放因子（2^level）
            float _LevelScale;
            // 当前层级的 snapped 中心位置（世界空间 XZ）
            float2 _SnappedCenter;
            // 当前层级索引（用于调试颜色）
            float _LevelIndex;
            // 过渡区域参数
            float _TransitionWidth;
            // 网格半尺寸（世界单位）
            float _GridHalfSize;

            // ─── LOD 调试颜色 ───
            static const float3 LOD_COLORS[9] = {
                float3(0.0, 1.0, 0.0),   // Level 0 - 绿
                float3(0.0, 0.8, 1.0),   // Level 1 - 青
                float3(0.2, 0.4, 1.0),   // Level 2 - 蓝
                float3(0.9, 0.9, 0.0),   // Level 3 - 黄
                float3(1.0, 0.5, 0.0),   // Level 4 - 橙
                float3(1.0, 0.2, 0.2),   // Level 5 - 红
                float3(0.9, 0.0, 0.6),   // Level 6 - 玫红
                float3(0.6, 0.0, 0.9),   // Level 7 - 紫
                float3(0.4, 0.4, 0.4)    // Level 8 - 灰
            };

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                float4 color : COLOR; // alpha = 过渡混合权重
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 worldUV : TEXCOORD0;     // 世界空间 UV（用于高度图采样）
                float3 worldPos : TEXCOORD1;
                float3 worldNormal : TEXCOORD2;
                float fogFactor : TEXCOORD3;
                float blendWeight : TEXCOORD4;  // 过渡混合权重
                float2 barycentric : TEXCOORD5; // 用于线框渲染
            };

            // ─── 从高度图采样高度值 ───
            float SampleHeight(float2 worldUV)
            {
                // worldUV 是 [0,1] 范围的地形 UV
                float h = SAMPLE_TEXTURE2D_LOD(_HeightMap, sampler_HeightMap, worldUV, 0).r;
                return h * _HeightScale;
            }

            // ─── 顶点着色器 ───
            // GPU Gems 2 的核心：在顶点着色器中采样高度图（Vertex Texture Fetch）
            Varyings vert(Attributes input)
            {
                Varyings output;

                // 网格顶点是以原点为中心的局部坐标
                // 乘以 _LevelScale 实现层级缩放（替代 transform.localScale）
                // 再加上 snapped center 得到世界位置
                float3 worldPos;
                worldPos.x = input.positionOS.x * _LevelScale + _SnappedCenter.x;
                worldPos.z = input.positionOS.z * _LevelScale + _SnappedCenter.y;
                worldPos.y = 0;

                // 计算世界空间 UV（地形 UV）
                float2 worldUV = float2(worldPos.x / _TerrainSize, worldPos.z / _TerrainSize);

                // ─── Vertex Texture Fetch：从高度图采样高度 ───
                // 这是 GPU Gems 2 Chapter 2 的核心技术
                float height = SampleHeight(worldUV);

                // ─── 过渡区域混合（Transition Region Blending）───
                // GPU Gems 2 Section 2.3.3: 在层级边界处混合高度值，消除接缝
                float blendWeight = input.color.a;

                if (blendWeight > 0.001)
                {
                    // 采样更粗糙层级的高度
                    // GPU Gems 2: 将世界坐标 snap 到外层网格间距，模拟外层的高度采样
                    // 外层间距 = 当前层级的基础间距 * _LevelScale * 2
                    // 由于网格的基础间距已经烘焙在顶点中，这里用世界坐标计算
                    float baseSpacing = _GridHalfSize * 2.0 / max(_LevelScale, 1.0); // 还原基础网格覆盖范围
                    float outerGridSpacing = baseSpacing / 64.0 * 2.0 * _LevelScale; // 近似外层间距
                    // 简化：直接用当前层级间距的 2 倍作为外层间距
                    float outerSpacing = _LevelScale * 2.0;
                    float2 snappedWorldPos = floor(float2(worldPos.x, worldPos.z) / outerSpacing + 0.5) * outerSpacing;
                    float2 outerUV = snappedWorldPos / _TerrainSize;
                    float outerHeight = SampleHeight(outerUV);

                    // 线性混合
                    height = lerp(height, outerHeight, blendWeight);
                }

                worldPos.y = height;

                // ─── 法线计算（通过中心差分采样邻近高度）───
                float texelSize = _LevelScale / _TerrainSize; // 当前层级对应的 UV 偏移
                float hL = SampleHeight(worldUV + float2(-texelSize, 0));
                float hR = SampleHeight(worldUV + float2(texelSize, 0));
                float hD = SampleHeight(worldUV + float2(0, -texelSize));
                float hU = SampleHeight(worldUV + float2(0, texelSize));

                float3 normal = normalize(float3(
                    (hL - hR) * _NormalStrength,
                    2.0 * _LevelScale,
                    (hD - hU) * _NormalStrength
                ));

                output.worldPos = worldPos;
                output.worldUV = worldUV;
                output.worldNormal = normal;
                output.blendWeight = blendWeight;
                output.positionCS = TransformWorldToHClip(worldPos);
                output.fogFactor = ComputeFogFactor(output.positionCS.z);
                output.barycentric = input.uv; // 简化的线框坐标

                return output;
            }

            // ─── 计算 VT Page 可视化颜色 ───
            // 根据世界 UV 确定当前像素所属的 mip level 和 page，
            // 返回对应 mip 的颜色 + page 边界线
            float3 ComputeVTPageVisualization(float2 worldUV, out float borderMask)
            {
                borderMask = 0;
                float2 pixelCoord = worldUV * _VTVirtualSize;
                int mipCount = (int)_VTMipCount;
                int pagePerLayer = (int)_VTPagePerLayer;

                // 从最精细的 mip 开始查找当前像素属于哪个 layer
                int selectedMip = mipCount - 1; // 默认最粗糙
                for (int m = 0; m < mipCount; m++)
                {
                    float4 rect = _ClipmapLayerRectArray[m];
                    // rect: (minPX, minPY, maxPX, maxPY)
                    if (pixelCoord.x >= rect.x && pixelCoord.x < rect.z &&
                        pixelCoord.y >= rect.y && pixelCoord.y < rect.w)
                    {
                        selectedMip = m;
                        break; // 找到最精细的覆盖层
                    }
                }

                // 计算该 mip 下的 page 局部 UV
                float4 uvst = _ClipmapLayerUVSTArray[selectedMip];
                // indirectUV = pixelCoord * uvst.xy + uvst.zw
                // 这个 UV 是 [0, pagePerLayer] 范围内的连续坐标
                float2 indirectUV = pixelCoord * uvst.x + float2(uvst.z, uvst.w);
                // page 内部的 UV（0~1 范围）
                float2 pageUV = frac(indirectUV);

                // 计算 page 边界线（抗锯齿）
                float2 pageDeriv = fwidth(pageUV);
                float borderWidth = 2.0; // 边界线宽度（像素）
                float2 borderAA = smoothstep(pageDeriv * borderWidth, pageDeriv * (borderWidth + 1.0), pageUV) *
                                  smoothstep(pageDeriv * borderWidth, pageDeriv * (borderWidth + 1.0), 1.0 - pageUV);
                borderMask = 1.0 - min(borderAA.x, borderAA.y);

                return VT_MIP_COLORS[clamp(selectedMip, 0, 8)];
            }

            // ─── 片段着色器 ───
            half4 frag(Varyings input) : SV_Target
            {
                // ─── VT Page 可视化模式 ───
                if (_ShowVTPages > 0.5)
                {
                    float borderMask;
                    float3 mipColor = ComputeVTPageVisualization(input.worldUV, borderMask);

                    // 添加简单光照让地形起伏可见
                    Light mainLight = GetMainLight();
                    float NdotL = saturate(dot(input.worldNormal, mainLight.direction));
                    float lighting = 0.3 + 0.7 * NdotL;

                    // 半透明 mip 颜色叠加在灰色地形上
                    float3 terrainGray = float3(0.4, 0.4, 0.4) * lighting;
                    float3 pageColor = mipColor * lighting;

                    // 混合：page 区域用 mip 颜色着色，边界线用白色高亮
                    float3 result = lerp(terrainGray, pageColor, 0.5);
                    result = lerp(result, float3(1, 1, 1), borderMask * 0.8);

                    return half4(result, 1.0);
                }

                // ─── LOD 调试颜色模式 ───
                if (_ShowLODColors > 0.5)
                {
                    int lodIdx = clamp((int)_LevelIndex, 0, 8);
                    float3 lodColor = LOD_COLORS[lodIdx];

                    // 添加简单光照
                    Light mainLight = GetMainLight();
                    float NdotL = saturate(dot(input.worldNormal, mainLight.direction));
                    float3 lit = lodColor * (0.3 + 0.7 * NdotL) * mainLight.color.rgb;

                    return half4(lit, 1.0);
                }

                // ─── 基于高度的颜色混合 ───
                float normalizedHeight = input.worldPos.y / _HeightScale;
                float colorBlend = saturate((normalizedHeight - _ColorBlendLow) / max(_ColorBlendHigh - _ColorBlendLow, 0.001));
                float3 albedo = lerp(_BaseColor.rgb, _HighColor.rgb, colorBlend);

                // ─── 光照计算 ───
                Light mainLight = GetMainLight();
                float NdotL = saturate(dot(input.worldNormal, mainLight.direction));

                // 简单的 Lambert + Ambient
                float3 ambient = float3(0.15, 0.18, 0.25);
                float3 diffuse = albedo * mainLight.color.rgb * NdotL;
                float3 finalColor = ambient * albedo + diffuse;

                // ─── 线框叠加（调试用）───
                if (_Wireframe > 0.5)
                {
                    // 使用屏幕空间导数实现简单线框效果
                    float2 grid = frac(input.worldUV * _HeightMap_TexelSize.zw / _LevelScale);
                    float2 gridDeriv = fwidth(grid);
                    float2 gridAA = smoothstep(gridDeriv * _WireWidth, gridDeriv * (_WireWidth + 1.0), grid) *
                                    smoothstep(gridDeriv * _WireWidth, gridDeriv * (_WireWidth + 1.0), 1.0 - grid);
                    float wire = 1.0 - min(gridAA.x, gridAA.y);
                    finalColor = lerp(finalColor, _WireColor.rgb, wire * _WireColor.a);
                }

                // 应用雾效
                finalColor = MixFog(finalColor, input.fogFactor);

                return half4(finalColor, 1.0);
            }
            ENDHLSL
        }

        // ─── Shadow Caster Pass ───
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            TEXTURE2D(_HeightMap);
            SAMPLER(sampler_HeightMap);

            CBUFFER_START(UnityPerMaterial)
                float4 _HeightMap_TexelSize;
                float _HeightScale;
                float _TerrainSize;
                float _NormalStrength;
                float4 _BaseColor;
                float4 _HighColor;
                float _ColorBlendLow;
                float _ColorBlendHigh;
                float _Wireframe;
                float4 _WireColor;
                float _WireWidth;
                float _ShowLODColors;
            CBUFFER_END

            float _LevelScale;
            float2 _SnappedCenter;
            float _LevelIndex;
            float _TransitionWidth;
            float _GridHalfSize;

            float3 _LightDirection;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                float4 color : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
            };

            float SampleHeight(float2 worldUV)
            {
                float h = SAMPLE_TEXTURE2D_LOD(_HeightMap, sampler_HeightMap, worldUV, 0).r;
                return h * _HeightScale;
            }

            Varyings vertShadow(Attributes input)
            {
                Varyings output;

                float3 worldPos;
                worldPos.x = input.positionOS.x * _LevelScale + _SnappedCenter.x;
                worldPos.z = input.positionOS.z * _LevelScale + _SnappedCenter.y;

                float2 worldUV = float2(worldPos.x / _TerrainSize, worldPos.z / _TerrainSize);
                worldPos.y = SampleHeight(worldUV);

                // 法线计算
                float texelSize = _LevelScale / _TerrainSize;
                float hL = SampleHeight(worldUV + float2(-texelSize, 0));
                float hR = SampleHeight(worldUV + float2(texelSize, 0));
                float hD = SampleHeight(worldUV + float2(0, -texelSize));
                float hU = SampleHeight(worldUV + float2(0, texelSize));
                float3 normal = normalize(float3(
                    (hL - hR) * _NormalStrength,
                    2.0 * _LevelScale,
                    (hD - hU) * _NormalStrength
                ));

                output.positionCS = TransformWorldToHClip(ApplyShadowBias(worldPos, normal, _LightDirection));

                #if UNITY_REVERSED_Z
                    output.positionCS.z = min(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                    output.positionCS.z = max(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif

                return output;
            }

            half4 fragShadow(Varyings input) : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }

        // ─── Depth Only Pass ───
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            ZWrite On
            ColorMask R

            HLSLPROGRAM
            #pragma vertex vertDepth
            #pragma fragment fragDepth

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_HeightMap);
            SAMPLER(sampler_HeightMap);

            CBUFFER_START(UnityPerMaterial)
                float4 _HeightMap_TexelSize;
                float _HeightScale;
                float _TerrainSize;
                float _NormalStrength;
                float4 _BaseColor;
                float4 _HighColor;
                float _ColorBlendLow;
                float _ColorBlendHigh;
                float _Wireframe;
                float4 _WireColor;
                float _WireWidth;
                float _ShowLODColors;
            CBUFFER_END

            float _LevelScale;
            float2 _SnappedCenter;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float4 color : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
            };

            Varyings vertDepth(Attributes input)
            {
                Varyings output;

                float3 worldPos;
                worldPos.x = input.positionOS.x * _LevelScale + _SnappedCenter.x;
                worldPos.z = input.positionOS.z * _LevelScale + _SnappedCenter.y;

                float2 worldUV = float2(worldPos.x / _TerrainSize, worldPos.z / _TerrainSize);
                float h = SAMPLE_TEXTURE2D_LOD(_HeightMap, sampler_HeightMap, worldUV, 0).r;
                worldPos.y = h * _HeightScale;

                output.positionCS = TransformWorldToHClip(worldPos);
                return output;
            }

            half4 fragDepth(Varyings input) : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
