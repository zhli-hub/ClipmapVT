using UnityEngine;

/// <summary>
/// Geometry Clipmap 网格生成器。
///
/// 基于 GPU Gems 2 Chapter 2 的网格拓扑结构：
///   - 最内层（Level 0）：完整的 (n) x (n) 网格
///   - 外层环（Level 1+）：由内层网格减去中心区域形成的环形网格
///
/// 网格在 XZ 平面上生成，顶点 Y 坐标为 0（由 shader 采样高度图设置）。
/// 所有网格以原点为中心，运行时通过 transform 平移到摄像机位置。
///
/// 关键参数 n：
///   GPU Gems 2 中使用 n = 2^k - 1（如 255），确保每个层级的网格尺寸为奇数，
///   这样中心顶点恰好在原点，且内外层的嵌套对齐正确。
///   本实现使用 gridSize 参数控制每边的顶点数。
/// </summary>
public static class ClipmapMeshGenerator
{
    /// <summary>
    /// 生成最内层（Level 0）的完整方形网格。
    /// 网格以原点为中心，范围为 [-halfSize, halfSize]。
    ///
    /// GPU Gems 2 中这是 "finest level" 的完整 footprint。
    /// </summary>
    /// <param name="gridSize">每边的顶点数（建议奇数，如 65, 129, 255）</param>
    /// <param name="gridSpacing">网格间距（世界单位）</param>
    /// <returns>生成的 Mesh</returns>
    public static Mesh GenerateFullGrid(int gridSize, float gridSpacing)
    {
        Mesh mesh = new Mesh();
        mesh.name = "ClipmapFullGrid";

        // 如果顶点数超过 65535，使用 32 位索引
        int vertexCount = gridSize * gridSize;
        if (vertexCount > 65535)
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;

        Vector3[] vertices = new Vector3[vertexCount];
        Vector2[] uvs = new Vector2[vertexCount];

        float halfSize = (gridSize - 1) * gridSpacing * 0.5f;

        for (int z = 0; z < gridSize; z++)
        {
            for (int x = 0; x < gridSize; x++)
            {
                int idx = x + z * gridSize;
                float px = x * gridSpacing - halfSize;
                float pz = z * gridSpacing - halfSize;
                vertices[idx] = new Vector3(px, 0f, pz);

                // UV 存储局部网格坐标（归一化到 [0,1]），shader 中会转换为世界 UV
                uvs[idx] = new Vector2((float)x / (gridSize - 1), (float)z / (gridSize - 1));
            }
        }

        // 三角形索引
        int quadCount = (gridSize - 1) * (gridSize - 1);
        int[] triangles = new int[quadCount * 6];
        int triIdx = 0;

        for (int z = 0; z < gridSize - 1; z++)
        {
            for (int x = 0; x < gridSize - 1; x++)
            {
                int bl = x + z * gridSize;
                int br = bl + 1;
                int tl = bl + gridSize;
                int tr = tl + 1;

                // 两个三角形组成一个四边形
                triangles[triIdx++] = bl;
                triangles[triIdx++] = tl;
                triangles[triIdx++] = tr;

                triangles[triIdx++] = bl;
                triangles[triIdx++] = tr;
                triangles[triIdx++] = br;
            }
        }

        mesh.vertices = vertices;
        mesh.uv = uvs;
        mesh.triangles = triangles;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        return mesh;
    }

    /// <summary>
    /// 生成外层环形网格（Level 1+）。
    ///
    /// 环形网格 = 外层完整网格 - 中心挖空区域。
    /// 外层尺寸为 gridSize x gridSize，中心挖空区域为 (gridSize/2+1) x (gridSize/2+1)。
    ///
    /// GPU Gems 2 中的环由 12 个 footprint block + fixup + trim 组成，
    /// 本实现简化为直接生成带孔的环形网格，效果等价但实现更简洁。
    ///
    /// 过渡区域（Transition Region）：
    ///   环形网格的最外圈顶点属于过渡区域，shader 中会在这些顶点上
    ///   混合当前层级和外层的高度值，消除层级边界的接缝。
    /// </summary>
    /// <param name="gridSize">每边的顶点数（与内层相同）</param>
    /// <param name="gridSpacing">该层级的网格间距</param>
    /// <returns>生成的环形 Mesh</returns>
    public static Mesh GenerateRingGrid(int gridSize, float gridSpacing)
    {
        Mesh mesh = new Mesh();
        mesh.name = "ClipmapRingGrid";

        // 环形网格的外层尺寸
        int outerSize = gridSize;
        // 中心挖空区域的尺寸（内层占据的区域，在当前层级的网格坐标下）
        // 内层的 gridSize 个顶点，间距是当前层级的一半，所以占据 gridSize/2 个当前层级的格子
        // 加上 1 个顶点的边界重叠
        int holeHalfSize = gridSize / 4; // 中心挖空区域的半径（以当前层级网格格子数计）

        float halfSize = (outerSize - 1) * gridSpacing * 0.5f;

        // 先收集所有有效顶点（不在挖空区域内的）
        // 使用索引映射：fullIndex -> compactIndex
        int[] indexMap = new int[outerSize * outerSize];
        int validCount = 0;

        int centerX = outerSize / 2;
        int centerZ = outerSize / 2;

        for (int z = 0; z < outerSize; z++)
        {
            for (int x = 0; x < outerSize; x++)
            {
                int fullIdx = x + z * outerSize;

                // 判断是否在挖空区域内（严格内部，边界保留）
                bool inHole = (x > centerX - holeHalfSize && x < centerX + holeHalfSize &&
                               z > centerZ - holeHalfSize && z < centerZ + holeHalfSize);

                if (inHole)
                {
                    indexMap[fullIdx] = -1;
                }
                else
                {
                    indexMap[fullIdx] = validCount;
                    validCount++;
                }
            }
        }

        if (validCount > 65535)
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;

        Vector3[] vertices = new Vector3[validCount];
        Vector2[] uvs = new Vector2[validCount];

        for (int z = 0; z < outerSize; z++)
        {
            for (int x = 0; x < outerSize; x++)
            {
                int fullIdx = x + z * outerSize;
                int compactIdx = indexMap[fullIdx];
                if (compactIdx < 0) continue;

                float px = x * gridSpacing - halfSize;
                float pz = z * gridSpacing - halfSize;
                vertices[compactIdx] = new Vector3(px, 0f, pz);
                uvs[compactIdx] = new Vector2((float)x / (outerSize - 1), (float)z / (outerSize - 1));
            }
        }

        // 生成三角形（只生成四个顶点都有效的四边形）
        System.Collections.Generic.List<int> triList = new System.Collections.Generic.List<int>();

        for (int z = 0; z < outerSize - 1; z++)
        {
            for (int x = 0; x < outerSize - 1; x++)
            {
                int bl = indexMap[x + z * outerSize];
                int br = indexMap[(x + 1) + z * outerSize];
                int tl = indexMap[x + (z + 1) * outerSize];
                int tr = indexMap[(x + 1) + (z + 1) * outerSize];

                // 只有四个顶点都有效时才生成四边形
                if (bl >= 0 && br >= 0 && tl >= 0 && tr >= 0)
                {
                    triList.Add(bl);
                    triList.Add(tl);
                    triList.Add(tr);

                    triList.Add(bl);
                    triList.Add(tr);
                    triList.Add(br);
                }
            }
        }

        mesh.vertices = vertices;
        mesh.uv = uvs;
        mesh.triangles = triList.ToArray();
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        return mesh;
    }

    /// <summary>
    /// 生成带过渡区域标记的完整网格。
    ///
    /// 与 GenerateFullGrid 相同，但额外在顶点颜色的 alpha 通道中
    /// 存储过渡混合权重：
    ///   - 内部顶点：alpha = 0（完全使用当前层级的高度）
    ///   - 边缘顶点：alpha = 1（完全使用外层的高度）
    ///   - 过渡区域：alpha 在 [0, 1] 之间线性插值
    ///
    /// 这实现了 GPU Gems 2 中描述的 "transition region" 平滑过渡。
    /// </summary>
    /// <param name="gridSize">每边的顶点数</param>
    /// <param name="gridSpacing">网格间距</param>
    /// <param name="transitionWidth">过渡区域宽度（以网格格子数计）</param>
    /// <returns>带过渡标记的 Mesh</returns>
    public static Mesh GenerateFullGridWithTransition(int gridSize, float gridSpacing, int transitionWidth)
    {
        Mesh mesh = new Mesh();
        mesh.name = "ClipmapFullGridTransition";

        int vertexCount = gridSize * gridSize;
        if (vertexCount > 65535)
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;

        Vector3[] vertices = new Vector3[vertexCount];
        Vector2[] uvs = new Vector2[vertexCount];
        Color[] colors = new Color[vertexCount];

        float halfSize = (gridSize - 1) * gridSpacing * 0.5f;
        int halfGrid = (gridSize - 1) / 2;

        for (int z = 0; z < gridSize; z++)
        {
            for (int x = 0; x < gridSize; x++)
            {
                int idx = x + z * gridSize;
                float px = x * gridSpacing - halfSize;
                float pz = z * gridSpacing - halfSize;
                vertices[idx] = new Vector3(px, 0f, pz);
                uvs[idx] = new Vector2((float)x / (gridSize - 1), (float)z / (gridSize - 1));

                // 计算过渡混合权重
                // 距离边缘的最小距离（以格子数计）
                int distToEdge = Mathf.Min(
                    Mathf.Min(x, gridSize - 1 - x),
                    Mathf.Min(z, gridSize - 1 - z)
                );

                float blend = 0f;
                if (transitionWidth > 0 && distToEdge < transitionWidth)
                {
                    blend = 1f - (float)distToEdge / transitionWidth;
                }

                colors[idx] = new Color(1f, 1f, 1f, blend);
            }
        }

        // 三角形索引
        int quadCount = (gridSize - 1) * (gridSize - 1);
        int[] triangles = new int[quadCount * 6];
        int triIdx = 0;

        for (int z = 0; z < gridSize - 1; z++)
        {
            for (int x = 0; x < gridSize - 1; x++)
            {
                int bl = x + z * gridSize;
                int br = bl + 1;
                int tl = bl + gridSize;
                int tr = tl + 1;

                triangles[triIdx++] = bl;
                triangles[triIdx++] = tl;
                triangles[triIdx++] = tr;

                triangles[triIdx++] = bl;
                triangles[triIdx++] = tr;
                triangles[triIdx++] = br;
            }
        }

        mesh.vertices = vertices;
        mesh.uv = uvs;
        mesh.colors = colors;
        mesh.triangles = triangles;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        return mesh;
    }

    /// <summary>
    /// 生成带过渡区域标记的环形网格。
    ///
    /// 与 GenerateRingGrid 相同，但额外在顶点颜色中存储过渡混合权重。
    /// 环形网格有两个过渡区域：
    ///   - 外边缘：与更粗糙的外层混合
    ///   - 内边缘：与更精细的内层混合（通常不需要，因为内层会覆盖）
    /// </summary>
    public static Mesh GenerateRingGridWithTransition(int gridSize, float gridSpacing, int transitionWidth)
    {
        Mesh mesh = new Mesh();
        mesh.name = "ClipmapRingGridTransition";

        int outerSize = gridSize;
        int holeHalfSize = gridSize / 4;

        float halfSize = (outerSize - 1) * gridSpacing * 0.5f;

        int centerX = outerSize / 2;
        int centerZ = outerSize / 2;

        // 索引映射
        int[] indexMap = new int[outerSize * outerSize];
        int validCount = 0;

        for (int z = 0; z < outerSize; z++)
        {
            for (int x = 0; x < outerSize; x++)
            {
                int fullIdx = x + z * outerSize;
                bool inHole = (x > centerX - holeHalfSize && x < centerX + holeHalfSize &&
                               z > centerZ - holeHalfSize && z < centerZ + holeHalfSize);

                if (inHole)
                {
                    indexMap[fullIdx] = -1;
                }
                else
                {
                    indexMap[fullIdx] = validCount;
                    validCount++;
                }
            }
        }

        if (validCount > 65535)
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;

        Vector3[] vertices = new Vector3[validCount];
        Vector2[] uvs = new Vector2[validCount];
        Color[] colors = new Color[validCount];

        for (int z = 0; z < outerSize; z++)
        {
            for (int x = 0; x < outerSize; x++)
            {
                int fullIdx = x + z * outerSize;
                int compactIdx = indexMap[fullIdx];
                if (compactIdx < 0) continue;

                float px = x * gridSpacing - halfSize;
                float pz = z * gridSpacing - halfSize;
                vertices[compactIdx] = new Vector3(px, 0f, pz);
                uvs[compactIdx] = new Vector2((float)x / (outerSize - 1), (float)z / (outerSize - 1));

                // 过渡混合权重：基于到外边缘的距离
                int distToOuterEdge = Mathf.Min(
                    Mathf.Min(x, outerSize - 1 - x),
                    Mathf.Min(z, outerSize - 1 - z)
                );

                float blend = 0f;
                if (transitionWidth > 0 && distToOuterEdge < transitionWidth)
                {
                    blend = 1f - (float)distToOuterEdge / transitionWidth;
                }

                colors[compactIdx] = new Color(1f, 1f, 1f, blend);
            }
        }

        // 三角形
        System.Collections.Generic.List<int> triList = new System.Collections.Generic.List<int>();

        for (int z = 0; z < outerSize - 1; z++)
        {
            for (int x = 0; x < outerSize - 1; x++)
            {
                int bl = indexMap[x + z * outerSize];
                int br = indexMap[(x + 1) + z * outerSize];
                int tl = indexMap[x + (z + 1) * outerSize];
                int tr = indexMap[(x + 1) + (z + 1) * outerSize];

                if (bl >= 0 && br >= 0 && tl >= 0 && tr >= 0)
                {
                    triList.Add(bl);
                    triList.Add(tl);
                    triList.Add(tr);

                    triList.Add(bl);
                    triList.Add(tr);
                    triList.Add(br);
                }
            }
        }

        mesh.vertices = vertices;
        mesh.uv = uvs;
        mesh.colors = colors;
        mesh.triangles = triList.ToArray();
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        return mesh;
    }
}
