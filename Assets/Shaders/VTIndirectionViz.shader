Shader "Hidden/VT/IndirectionViz"
{
    Properties
    {
        _MainTex ("Indirection Texture", 2DArray) = "" {}
        _SliceIndex ("Layer Index", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            ZTest Always ZWrite Off Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma require 2darray

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D_ARRAY(_MainTex);
            SAMPLER(sampler_MainTex);
            float _SliceIndex;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varyings vert(Attributes input)
            {
                Varyings output;
                output.positionCS = float4(input.positionOS.xy, 0, 1);
                output.uv = input.uv;
                return output;
            }

            // 伪随机哈希，将整数索引映射为可区分的颜色
            float3 HashColor(float val)
            {
                float3 c;
                c.r = frac(sin(val * 12.9898) * 43758.5453);
                c.g = frac(sin(val * 78.233) * 43758.5453);
                c.b = frac(sin(val * 45.164) * 43758.5453);
                return saturate(c * 0.8 + 0.2);
            }

            half4 frag(Varyings input) : SV_Target
            {
                half4 data = SAMPLE_TEXTURE2D_ARRAY(_MainTex, sampler_MainTex, input.uv, _SliceIndex);

                // data.r = physTileX/255, data.g = physTileY/255, data.b = mipLevel/255, data.a = physDepth/255
                // 将 R+G+A 组合为唯一 Tile ID，映射为颜色
                float tileId = data.r * 255.0 + data.g * 255.0 * 16.0 + data.a * 255.0 * 256.0;

                // 全为 0 表示无效映射，显示为深灰色
                if (data.r == 0 && data.g == 0 && data.b == 0 && data.a == 0)
                    return half4(0.15, 0.15, 0.15, 1);

                float3 color = HashColor(tileId);
                return half4(color, 1);
            }
            ENDHLSL
        }
    }
}
