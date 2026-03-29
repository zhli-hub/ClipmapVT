Shader "Hidden/VT/RenderPage"
{
    Properties
    {
        _MainTex ("Main Texture", 2D) = "white" {}
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        // Pass 0: 渲染 Page 内容到物理纹理（基色）
        Pass
        {
            Name "RenderPageBaseColor"
            ZTest Always
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #pragma enable_d3d11_debug_symbols

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            // 高度图（可选，用于生成基于高度的颜色）
            TEXTURE2D(_HeightMap);
            SAMPLER(sampler_HeightMap);
            float _HeightScale;
            float _HasHeightMap;

            UNITY_INSTANCING_BUFFER_START(Prop)
                // xy: 虚拟纹理 UV 缩放, zw: 虚拟纹理 UV 偏移
                UNITY_DEFINE_INSTANCED_PROP(float4, _VirtualTextureUVTransform)
                // xy: NDC 空间缩放, zw: NDC 空间平移（物理 Tile 位置）
                UNITY_DEFINE_INSTANCED_PROP(float4, _PhysicalTileTransform)
            UNITY_INSTANCING_BUFFER_END(Prop)

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 terrainUV : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, output);

                // 使用自定义 instanced property 计算 clip space 位置，
                // 不使用 UNITY_MATRIX_M，因为 URP 的 Camera Relative Rendering
                // 会将相机世界坐标加到 M 矩阵的平移上，导致 NDC 坐标错误。
                float4 tileTransform = UNITY_ACCESS_INSTANCED_PROP(Prop, _PhysicalTileTransform);
                float2 ndcPos = input.positionOS.xy * tileTransform.xy + tileTransform.zw;
                output.positionCS = float4(ndcPos, 0, 1);
                output.uv = input.uv;

                // 读取实例化的 UV 变换参数
                // xy: 缩放, zw: 偏移
                // terrainUV = uv * scale + offset → 对应虚拟纹理中该 Page 的 UV 范围
                float4 uvTransform = UNITY_ACCESS_INSTANCED_PROP(Prop, _VirtualTextureUVTransform);
                output.terrainUV = input.uv * uvTransform.xy + uvTransform.zw;

                return output;
            }

            // 生成棋盘格调试图案
            // terrainUV: 地形全局 UV [0,1]，地形尺寸 1024m
            // 一个格子 = 1米，terrainUV * 1024 得到世界坐标（米），floor 后取奇偶生成棋盘格
            // 不同 mip 的 Page 覆盖的 terrainUV 范围不同，格子密度自然不同：
            //   - mip 0 的 Page 覆盖 1m → 物理 Tile 内约 1 个格子
            //   - mip 6 的 Page 覆盖 64m → 物理 Tile 内约 64 个格子
            float3 DebugCheckerboard(float2 terrainUV)
            {
                // terrainUV * 1024 = 世界坐标（米），每个整数边界就是 1 米
                float2 worldPos = terrainUV * 1024.0;
                // floor 后对 2 取模，x+y 的奇偶性决定黑白
                float checker = fmod(floor(worldPos.x) + floor(worldPos.y), 2.0);
                checker = abs(checker); // 避免负数取模的问题

                // 用全局 UV 坐标生成渐变色，方便观察 Page 的空间位置
                float3 baseColor = float3(
                    terrainUV.x * 0.8 + 0.1,
                    terrainUV.y * 0.8 + 0.1,
                    0.3
                );

                float3 altColor = baseColor * 0.6;
                return lerp(altColor, baseColor, checker);
            }

            half4 frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);

                float2 terrainUV = input.terrainUV;

                // 如果有高度图，基于高度生成颜色
                if (_HasHeightMap > 0.5)
                {
                    float h = SAMPLE_TEXTURE2D(_HeightMap, sampler_HeightMap, terrainUV).r;
                    // 基于高度的简单着色
                    float3 lowColor = float3(0.2, 0.5, 0.1);  // 绿色（低处）
                    float3 highColor = float3(0.6, 0.55, 0.4); // 棕色（高处）
                    float3 color = lerp(lowColor, highColor, saturate(h));
                    return half4(color, 1.0);
                }

                // 没有高度图时，生成调试棋盘格
                // 直接使用 terrainUV 生成棋盘格，不同 mip 的 Page 格子密度自然不同
                float3 debugColor = DebugCheckerboard(terrainUV);
                return half4(debugColor, 1.0);
            }
            ENDHLSL
        }
    }

    FallBack Off
}
