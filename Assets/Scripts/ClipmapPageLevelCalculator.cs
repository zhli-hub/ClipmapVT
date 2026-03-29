using UnityEngine;

/// <summary>
/// 基于 Clipmap 技术的虚拟纹理 Page Mip Level 计算器
///
/// 场景参数：
///   - 地形大小：1024 x 1024 世界单位
///   - Page 大小：4 x 4 世界单位
///   - Page 网格：256 x 256 个 page（对应 MipLevel 0）
///   - MipMap 层级：0 ~ 8（共 9 级，Level 8 时整个地形为 1 个 page）
///
/// Clipmap 原理：
///   每个 MipLevel k 对应一个裁剪窗口，窗口以摄像机投影中心为中心。
///   窗口在 page 坐标系下的半径为 clipPageRadius（固定值）。
///   某个 page 应使用最小的（最高精度的）、且该 page 落在其裁剪窗口内的层级。
///   若所有层级窗口都不覆盖该 page，则使用最粗糙的层级（maxMipLevel）。
/// </summary>
[ExecuteInEditMode]
public class ClipmapPageLevelCalculator : MonoBehaviour
{
    [Header("地形参数")]
    [Tooltip("地形世界空间大小（正方形边长）")]
    public float terrainSize = 1024f;

    [Tooltip("单个 Page 的世界空间大小（正方形边长）")]
    public float pageWorldSize = 4f;

    [Header("Clipmap 参数")]
    [Tooltip("每个 Clipmap 层级的裁剪窗口半径（以 page 数量计，Level 0 下的 page 为单位）")]
    public int clipPageRadius = 32;

    [Header("摄像机")]
    public Camera targetCamera;

    // 派生参数（只读，运行时计算）
    private int _pageCountPerSide;   // Level 0 下每边的 page 数量（256）
    private int _maxMipLevel;        // 最大 MipMap 层级（log2(pageCountPerSide)）

    // 结果缓存：每个 page 对应的 mip level，索引 [x + z * pageCountPerSide]
    private int[] _pageMipLevels;

    // 虚拟纹理页表：管理所有 mip level 下的 page 数据及活跃状态
    private VirtualTexturePageTable _pageTable;

    // 增量更新：上一帧摄像机的 page 坐标（整数，以 Level-0 page 为单位）
    private int _lastCamPageX;
    private int _lastCamPageZ;
    private bool _initialized;

    private void Awake()
    {
        _pageCountPerSide = Mathf.RoundToInt(terrainSize / pageWorldSize); // 256
        _maxMipLevel = Mathf.RoundToInt(Mathf.Log(_pageCountPerSide, 2));  // 8

        _pageMipLevels = new int[_pageCountPerSide * _pageCountPerSide];

        // 创建虚拟纹理页表
        _pageTable = new VirtualTexturePageTable(terrainSize, pageWorldSize);

        if (targetCamera == null)
            targetCamera = Camera.main;

        _initialized = false;
    }

    private void Update()
    {
        if (targetCamera == null) return;
        UpdatePageMipLevels();
    }

    /// <summary>
    /// 根据摄像机当前位置，使用增量更新策略刷新 page 的 mip level。
    /// 首帧全量计算；后续帧对每个 mip 层级，只更新新旧裁剪窗口的差异区域（环形条带）。
    ///
    /// 核心原理：
    ///   每个层级 k 的裁剪窗口在 Level-0 page 坐标下的半径为 clipPageRadius * 2^k。
    ///   摄像机从 (lastX, lastZ) 移动到 (curX, curZ) 后，层级 k 的窗口也随之平移。
    ///   需要重算的区域 = 新窗口 ∪ 旧窗口 - 新窗口 ∩ 旧窗口（对称差集）。
    ///   对称差集可以分解为：新窗口中不在旧窗口内的部分 + 旧窗口中不在新窗口内的部分。
    ///   为了简化，我们取所有层级的"新旧窗口并集"作为需要重算的范围，
    ///   但只重算那些 mip level 可能发生变化的 page。
    ///
    /// 实际策略：
    ///   对每个层级 k（从 0 到 maxMipLevel），计算该层级新旧窗口的差异条带，
    ///   对差异条带内的 page 重新计算 mip level。
    ///   使用 _dirtyFlags 避免同一个 page 被重复计算。
    /// </summary>
    public void UpdatePageMipLevels()
    {
        Vector3 camPos = targetCamera.transform.position;

        // 将摄像机位置转换为 Level-0 page 坐标（取整，以 page 为单位）
        int camPageX = Mathf.FloorToInt(camPos.x / pageWorldSize);
        int camPageZ = Mathf.FloorToInt(camPos.z / pageWorldSize);

        // 首帧：全量初始化
        if (!_initialized)
        {
            InitAllPageMipLevels(camPageX, camPageZ);
            _lastCamPageX = camPageX;
            _lastCamPageZ = camPageZ;
            _initialized = true;

            // 全量同步到虚拟纹理页表
            _pageTable.UpdateFromClipmapResult(_pageMipLevels);
            return;
        }

        int deltaX = camPageX - _lastCamPageX;
        int deltaZ = camPageZ - _lastCamPageZ;

        // 摄像机未移动，无需更新
        if (deltaX == 0 && deltaZ == 0)
            return;

        // 移动量过大，直接全量重算
        if (Mathf.Abs(deltaX) >= _pageCountPerSide || Mathf.Abs(deltaZ) >= _pageCountPerSide)
        {
            InitAllPageMipLevels(camPageX, camPageZ);
            _lastCamPageX = camPageX;
            _lastCamPageZ = camPageZ;

            // 全量同步到虚拟纹理页表
            _pageTable.UpdateFromClipmapResult(_pageMipLevels);
            return;
        }

        // 统一使用整数 page 坐标作为 ComputePageMipLevel 的输入，
        // 确保与 InitAllPageMipLevels 的计算基准完全一致。
        float camPageXf = (float)camPageX;
        float camPageZf = (float)camPageZ;

        // --- 多层级增量更新 ---
        // 对每个层级 k，该层级的裁剪窗口在 Level-0 page 坐标下的半径为：
        //   radius_k = clipPageRadius * 2^k
        // 旧窗口中心 = (_lastCamPageX, _lastCamPageZ)，新窗口中心 = (camPageX, camPageZ)
        // 需要重算的区域 = 在新窗口或旧窗口内、但不同时在两者内的 page
        //
        // 优化：我们不需要精确计算对称差集，而是计算"新旧窗口并集的外接矩形"，
        // 然后只遍历其中"不在新旧窗口交集内"的 page。
        // 但更高效的做法是：按 X/Z 方向分别处理差异条带。

        // 为避免重复计算，使用标记数组
        if (_dirtyFlags == null || _dirtyFlags.Length != _pageMipLevels.Length)
            _dirtyFlags = new bool[_pageMipLevels.Length];
        else
            System.Array.Clear(_dirtyFlags, 0, _dirtyFlags.Length);

        // 保存更新前的 mip level 快照（用于增量同步到页表）
        if (_oldMipLevels == null || _oldMipLevels.Length != _pageMipLevels.Length)
            _oldMipLevels = new int[_pageMipLevels.Length];
        System.Array.Copy(_pageMipLevels, _oldMipLevels, _pageMipLevels.Length);

        for (int k = 0; k <= _maxMipLevel; k++)
        {
            int radiusK = clipPageRadius * (1 << k); // Level-0 page 坐标下的半径

            // 精确的窗口范围推导：
            // ComputePageMipLevel 中层级 k 覆盖 page px 的条件为：
            //   |px + 0.5 - camX| <= radiusK
            // 即 camX - radiusK - 0.5 <= px <= camX + radiusK - 0.5
            // 由于 camX 和 px 都是整数，等价于：
            //   px >= camX - radiusK
            //   px <= camX + radiusK - 1

            // 旧窗口范围 [oldMinX, oldMaxX] x [oldMinZ, oldMaxZ]
            int oldMinX = _lastCamPageX - radiusK;
            int oldMaxX = _lastCamPageX + radiusK - 1;
            int oldMinZ = _lastCamPageZ - radiusK;
            int oldMaxZ = _lastCamPageZ + radiusK - 1;

            // 新窗口范围
            int newMinX = camPageX - radiusK;
            int newMaxX = camPageX + radiusK - 1;
            int newMinZ = camPageZ - radiusK;
            int newMaxZ = camPageZ + radiusK - 1;

            // 并集的外接矩形（需要检查的范围）
            int unionMinX = Mathf.Min(oldMinX, newMinX);
            int unionMaxX = Mathf.Max(oldMaxX, newMaxX);
            int unionMinZ = Mathf.Min(oldMinZ, newMinZ);
            int unionMaxZ = Mathf.Max(oldMaxZ, newMaxZ);

            // 交集（两个窗口都覆盖的区域，这些 page 的 mip level 不会因为这个层级而改变）
            int interMinX = Mathf.Max(oldMinX, newMinX);
            int interMaxX = Mathf.Min(oldMaxX, newMaxX);
            int interMinZ = Mathf.Max(oldMinZ, newMinZ);
            int interMaxZ = Mathf.Min(oldMaxZ, newMaxZ);

            // Clamp 到地形范围
            unionMinX = Mathf.Max(unionMinX, 0);
            unionMaxX = Mathf.Min(unionMaxX, _pageCountPerSide - 1);
            unionMinZ = Mathf.Max(unionMinZ, 0);
            unionMaxZ = Mathf.Min(unionMaxZ, _pageCountPerSide - 1);

            // 遍历并集范围内的 page，跳过交集内的 page
            for (int pz = unionMinZ; pz <= unionMaxZ; pz++)
            {
                for (int px = unionMinX; px <= unionMaxX; px++)
                {
                    // 如果在交集内，则该 page 在这个层级上没有变化，跳过
                    if (px >= interMinX && px <= interMaxX &&
                        pz >= interMinZ && pz <= interMaxZ)
                        continue;

                    int idx = px + pz * _pageCountPerSide;

                    // 避免重复计算（可能被更低层级已经标记过）
                    if (_dirtyFlags[idx])
                        continue;

                    _dirtyFlags[idx] = true;
                    _pageMipLevels[idx] = ComputePageMipLevel(px, pz, camPageXf, camPageZf);
                }
            }
        }

        // 增量同步到虚拟纹理页表
        _pageTable.UpdateFromClipmapResultIncremental(_pageMipLevels, _dirtyFlags, _oldMipLevels);

        _lastCamPageX = camPageX;
        _lastCamPageZ = camPageZ;
    }

    // 脏标记数组，用于增量更新时避免同一 page 被重复计算
    private bool[] _dirtyFlags;

    // 增量更新前的 mip level 快照，用于增量同步到页表时对比新旧值
    private int[] _oldMipLevels;

    /// <summary>
    /// 全量计算所有 page 的 mip level（仅首帧或大幅跳跃时调用）。
    /// </summary>
    private void InitAllPageMipLevels(int camPageX, int camPageZ)
    {
        float camPageXf = camPageX;
        float camPageZf = camPageZ;

        for (int pz = 0; pz < _pageCountPerSide; pz++)
        {
            for (int px = 0; px < _pageCountPerSide; px++)
            {
                _pageMipLevels[px + pz * _pageCountPerSide] =
                    ComputePageMipLevel(px, pz, camPageXf, camPageZf);
            }
        }
    }

    /// <summary>
    /// 计算单个 page (px, pz) 在 Clipmap 中应使用的 mip level。
    ///
    /// 算法：
    ///   从 Level 0（最高精度）开始向上遍历每个层级 k。
    ///   在 Level k 下，page 中心的坐标为 (px / 2^k, pz / 2^k)，
    ///   摄像机对应的坐标为 (camPageX / 2^k, camPageZ / 2^k)。
    ///   若该 page 中心落在以摄像机为中心、半径为 clipPageRadius 的窗口内，
    ///   则该 page 使用 Level k，停止搜索。
    ///   若所有层级都不覆盖，则使用 maxMipLevel。
    /// </summary>
    private int ComputePageMipLevel(int px, int pz, float camPageX, float camPageZ)
    {
        for (int k = 0; k <= _maxMipLevel; k++)
        {
            float scale = 1f / (1 << k); // 2^(-k)

            // 当前层级下，page 中心的坐标（以 Level-k page 为单位）
            // Level k 的 page 覆盖 2^k 个 Level-0 page，中心偏移 0.5
            float pageCenterX = (px + 0.5f) * scale;
            float pageCenterZ = (pz + 0.5f) * scale;

            // 摄像机在 Level k 下的 page 坐标
            float camX = camPageX * scale;
            float camZ = camPageZ * scale;

            // 切比雪夫距离（方形窗口，与 Clipmap 的方形裁剪区域一致）
            float distX = Mathf.Abs(pageCenterX - camX);
            float distZ = Mathf.Abs(pageCenterZ - camZ);
            float chebyshevDist = Mathf.Max(distX, distZ);

            if (chebyshevDist <= clipPageRadius)
                return k;
        }

        return _maxMipLevel;
    }

    /// <summary>
    /// 获取指定 page 坐标的 mip level（需先调用 UpdatePageMipLevels）。
    /// </summary>
    public int GetPageMipLevel(int pageX, int pageZ)
    {
        if (pageX < 0 || pageX >= _pageCountPerSide ||
            pageZ < 0 || pageZ >= _pageCountPerSide)
            return _maxMipLevel;

        return _pageMipLevels[pageX + pageZ * _pageCountPerSide];
    }

    /// <summary>
    /// 强制全量更新所有 page 的 mip level（忽略增量逻辑，立即重算全部）。
    /// 可通过 Inspector 按钮或外部调用触发。
    /// </summary>
    public void ForceFullUpdate()
    {
        if (targetCamera == null) return;

        Vector3 camPos = targetCamera.transform.position;
        int camPageX = Mathf.FloorToInt(camPos.x / pageWorldSize);
        int camPageZ = Mathf.FloorToInt(camPos.z / pageWorldSize);

        InitAllPageMipLevels(camPageX, camPageZ);
        _lastCamPageX = camPageX;
        _lastCamPageZ = camPageZ;
        _initialized = true;

        // 全量同步到虚拟纹理页表
        _pageTable.UpdateFromClipmapResult(_pageMipLevels);

        Debug.Log($"[Clipmap] 全量更新完成，摄像机 page 坐标: ({camPageX}, {camPageZ})");
    }

    /// <summary>
    /// 验证增量更新的正确性：将当前增量更新的结果与全量重算的结果逐 page 对比。
    /// 若发现不一致，会在 Console 中输出差异数量和前几个差异的详细信息。
    /// </summary>
    public void VerifyIncrementalUpdate()
    {
        if (targetCamera == null || !_initialized) return;

        Vector3 camPos = targetCamera.transform.position;
        int camPageX = Mathf.FloorToInt(camPos.x / pageWorldSize);
        int camPageZ = Mathf.FloorToInt(camPos.z / pageWorldSize);
        float camPageXf = (float)camPageX;
        float camPageZf = (float)camPageZ;

        int totalCount = _pageCountPerSide * _pageCountPerSide;
        int diffCount = 0;
        System.Text.StringBuilder sb = new System.Text.StringBuilder();

        for (int pz = 0; pz < _pageCountPerSide; pz++)
        {
            for (int px = 0; px < _pageCountPerSide; px++)
            {
                int idx = px + pz * _pageCountPerSide;
                int expected = ComputePageMipLevel(px, pz, camPageXf, camPageZf);
                int actual = _pageMipLevels[idx];

                if (expected != actual)
                {
                    diffCount++;
                    if (diffCount <= 10)
                    {
                        sb.AppendLine($"  page({px},{pz}): 增量={actual}, 全量={expected}");
                    }
                }
            }
        }

        if (diffCount == 0)
        {
            Debug.Log($"[Clipmap 验证] ✅ 通过！所有 {totalCount} 个 page 的 mip level 与全量计算一致。摄像机 page 坐标: ({camPageX}, {camPageZ})");
        }
        else
        {
            Debug.LogError($"[Clipmap 验证] ❌ 失败！{diffCount}/{totalCount} 个 page 不一致。摄像机 page 坐标: ({camPageX}, {camPageZ})\n{sb}");
        }
    }

    /// <summary>
    /// 获取完整的 page mip level 数组（行优先，Z 为行，X 为列）。
    /// </summary>
    public int[] GetAllPageMipLevels() => _pageMipLevels;

    /// <summary>
    /// 获取虚拟纹理页表实例。
    /// </summary>
    public VirtualTexturePageTable PageTable => _pageTable;

    /// <summary>
    /// 获取 Level 0 下每边的 page 数量。
    /// </summary>
    public int PageCountPerSide => _pageCountPerSide;

    /// <summary>
    /// 获取最大 MipMap 层级。
    /// </summary>
    public int MaxMipLevel => _maxMipLevel;

#if UNITY_EDITOR
    /// <summary>
    /// 在 Scene 视图中可视化 Clipmap 各层级的裁剪窗口边界。
    /// </summary>
    private void OnDrawGizmosSelected()
    {
        if (!Application.isPlaying) return;

        Vector3 camPos = targetCamera != null
            ? targetCamera.transform.position
            : Vector3.zero;

        float camPageX = camPos.x / pageWorldSize;
        float camPageZ = camPos.z / pageWorldSize;

        Color[] levelColors =
        {
            Color.green, Color.cyan, Color.yellow,
            Color.magenta, Color.red, Color.white,
            new Color(1f, 0.5f, 0f), new Color(0.5f, 0f, 1f), Color.gray
        };

        for (int k = 0; k <= _maxMipLevel; k++)
        {
            float scale = 1 << k; // 2^k，Level k 的 page 世界大小
            float halfSize = clipPageRadius * scale * pageWorldSize;

            float centerX = camPageX * pageWorldSize;
            float centerZ = camPageZ * pageWorldSize;

            Gizmos.color = levelColors[k % levelColors.Length];
            Gizmos.DrawWireCube(
                new Vector3(centerX, 0f, centerZ),
                new Vector3(halfSize * 2f, 0.1f, halfSize * 2f)
            );
        }
    }
#endif
}