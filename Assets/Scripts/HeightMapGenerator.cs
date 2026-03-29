using UnityEngine;

/// <summary>
/// 程序化高度图生成器。
///
/// 使用多层 Perlin 噪声（fBm - Fractional Brownian Motion）生成地形高度图。
/// 可在运行时或编辑器中使用。
///
/// 生成的高度图为 R16 格式的 Texture2D，值域 [0, 1]。
/// </summary>
public static class HeightMapGenerator
{
    /// <summary>
    /// 生成基于 fBm Perlin 噪声的高度图。
    /// </summary>
    /// <param name="size">纹理尺寸（正方形边长，建议 2 的幂次）</param>
    /// <param name="frequency">基础频率（越大地形越碎）</param>
    /// <param name="octaves">噪声叠加层数（越多细节越丰富）</param>
    /// <param name="persistence">每层振幅衰减系数（0~1）</param>
    /// <param name="lacunarity">每层频率增长系数（通常 2.0）</param>
    /// <param name="seed">随机种子（-1 表示随机）</param>
    /// <returns>生成的高度图纹理</returns>
    public static Texture2D GeneratePerlinHeightMap(
        int size = 512,
        float frequency = 0.005f,
        int octaves = 6,
        float persistence = 0.5f,
        float lacunarity = 2.0f,
        int seed = -1)
    {
        Texture2D tex = new Texture2D(size, size, TextureFormat.R16, false)
        {
            name = "ProceduralHeightMap",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };

        // 随机种子偏移
        float offsetX, offsetZ;
        if (seed < 0)
        {
            offsetX = Random.Range(0f, 10000f);
            offsetZ = Random.Range(0f, 10000f);
        }
        else
        {
            // 使用确定性种子
            System.Random rng = new System.Random(seed);
            offsetX = (float)(rng.NextDouble() * 10000.0);
            offsetZ = (float)(rng.NextDouble() * 10000.0);
        }

        float[] heights = new float[size * size];
        float maxH = float.MinValue;
        float minH = float.MaxValue;

        // 第一遍：计算原始高度值
        for (int z = 0; z < size; z++)
        {
            for (int x = 0; x < size; x++)
            {
                float h = 0f;
                float amplitude = 1f;
                float freq = frequency;

                for (int oct = 0; oct < octaves; oct++)
                {
                    float nx = (x + offsetX) * freq;
                    float nz = (z + offsetZ) * freq;
                    h += Mathf.PerlinNoise(nx, nz) * amplitude;

                    amplitude *= persistence;
                    freq *= lacunarity;
                }

                int idx = x + z * size;
                heights[idx] = h;
                if (h > maxH) maxH = h;
                if (h < minH) minH = h;
            }
        }

        // 第二遍：归一化到 [0, 1] 并应用平滑曲线
        float range = maxH - minH;
        if (range < 0.001f) range = 1f;

        Color[] pixels = new Color[size * size];
        for (int i = 0; i < heights.Length; i++)
        {
            float normalized = (heights[i] - minH) / range;
            // Hermite 平滑插值，让地形更自然
            normalized = normalized * normalized * (3f - 2f * normalized);
            pixels[i] = new Color(normalized, 0f, 0f, 1f);
        }

        tex.SetPixels(pixels);
        tex.Apply();

        return tex;
    }

    /// <summary>
    /// 生成带有山脊和山谷特征的高度图（使用 Ridged Multifractal 噪声）。
    /// </summary>
    public static Texture2D GenerateRidgedHeightMap(
        int size = 512,
        float frequency = 0.003f,
        int octaves = 6,
        float persistence = 0.5f,
        float lacunarity = 2.0f,
        int seed = -1)
    {
        Texture2D tex = new Texture2D(size, size, TextureFormat.R16, false)
        {
            name = "RidgedHeightMap",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear
        };

        float offsetX, offsetZ;
        if (seed < 0)
        {
            offsetX = Random.Range(0f, 10000f);
            offsetZ = Random.Range(0f, 10000f);
        }
        else
        {
            System.Random rng = new System.Random(seed);
            offsetX = (float)(rng.NextDouble() * 10000.0);
            offsetZ = (float)(rng.NextDouble() * 10000.0);
        }

        float[] heights = new float[size * size];
        float maxH = float.MinValue;
        float minH = float.MaxValue;

        for (int z = 0; z < size; z++)
        {
            for (int x = 0; x < size; x++)
            {
                float h = 0f;
                float amplitude = 1f;
                float freq = frequency;
                float weight = 1f;

                for (int oct = 0; oct < octaves; oct++)
                {
                    float nx = (x + offsetX) * freq;
                    float nz = (z + offsetZ) * freq;

                    // Ridged noise: 取绝对值并反转
                    float signal = Mathf.PerlinNoise(nx, nz) * 2f - 1f;
                    signal = 1f - Mathf.Abs(signal);
                    signal *= signal; // 平方使山脊更尖锐

                    signal *= weight;
                    weight = Mathf.Clamp01(signal * 2f);

                    h += signal * amplitude;
                    amplitude *= persistence;
                    freq *= lacunarity;
                }

                int idx = x + z * size;
                heights[idx] = h;
                if (h > maxH) maxH = h;
                if (h < minH) minH = h;
            }
        }

        float range = maxH - minH;
        if (range < 0.001f) range = 1f;

        Color[] pixels = new Color[size * size];
        for (int i = 0; i < heights.Length; i++)
        {
            float normalized = (heights[i] - minH) / range;
            pixels[i] = new Color(normalized, 0f, 0f, 1f);
        }

        tex.SetPixels(pixels);
        tex.Apply();

        return tex;
    }
}
