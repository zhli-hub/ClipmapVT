using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// 虚拟纹理页表（Page Table）。
///
/// 管理所有 mip level 下的 page 数据，支持通过 mip0 的 page 坐标查询任意 mip level 的 page。
///
/// 数据组织：
///   每个 mip level k 有 (pageCountPerSide / 2^k)^2 个 page，
///   内部使用一维数组存储，索引为 [pageX + pageZ * pagesPerSideAtLevel]。
///   所有 mip level 的数组存储在 _pages[k] 中。
///
/// 查询方式：
///   GetPage(mipLevel, mip0PageX, mip0PageZ)
///   输入的 page 坐标始终是 mip0 下的坐标，内部自动转换为对应 mip level 的坐标。
///   例如：mip0 的 (0,0) 和 (1,0) 都映射到 mip1 的 (0,0)。
/// </summary>
public class VirtualTexturePageTable
{
    // 地形参数
    private readonly float _terrainSize;
    private readonly float _pageWorldSize;    // mip0 下单个 page 的世界大小
    private readonly int _pageCountPerSide;   // mip0 下每边的 page 数量（256）
    private readonly int _maxMipLevel;        // 最大 mip level（8）

    // 每个 mip level 的 page 数组
    // _pages[k] 的长度为 (pageCountPerSide / 2^k)^2
    private readonly VirtualTexturePage[][] _pages;

    // 每个 mip level 下每边的 page 数量缓存
    private readonly int[] _pagesPerSideAtLevel;

    // 活跃 page 集合：记录当前 clipmap 决定使用的 page
    // key = mipLevel，value = 该 mip level 下活跃的 page 索引集合（pageX + pageZ * pagesPerSide）
    private readonly HashSet<int>[] _activePages;

    /// <summary>
    /// 构造页表，预计算所有 mip level 下所有 page 的数据。
    /// </summary>
    /// <param name="terrainSize">地形世界空间大小（正方形边长）</param>
    /// <param name="pageWorldSize">mip0 下单个 page 的世界空间大小</param>
    public VirtualTexturePageTable(float terrainSize, float pageWorldSize)
    {
        _terrainSize = terrainSize;
        _pageWorldSize = pageWorldSize;
        _pageCountPerSide = Mathf.RoundToInt(terrainSize / pageWorldSize);
        _maxMipLevel = Mathf.RoundToInt(Mathf.Log(_pageCountPerSide, 2));

        _pagesPerSideAtLevel = new int[_maxMipLevel + 1];
        _pages = new VirtualTexturePage[_maxMipLevel + 1][];
        _activePages = new HashSet<int>[_maxMipLevel + 1];

        // 预计算所有 mip level 的 page 数据
        for (int k = 0; k <= _maxMipLevel; k++)
        {
            int pagesPerSide = _pageCountPerSide >> k; // pageCountPerSide / 2^k
            _pagesPerSideAtLevel[k] = pagesPerSide;
            _activePages[k] = new HashSet<int>();

            int totalPages = pagesPerSide * pagesPerSide;
            _pages[k] = new VirtualTexturePage[totalPages];

            // 该 mip level 下单个 page 的世界大小
            float pageSizeAtLevel = _pageWorldSize * (1 << k);

            for (int pz = 0; pz < pagesPerSide; pz++)
            {
                for (int px = 0; px < pagesPerSide; px++)
                {
                    // 世界空间矩形
                    float worldMinX = px * pageSizeAtLevel;
                    float worldMinZ = pz * pageSizeAtLevel;
                    float worldMaxX = worldMinX + pageSizeAtLevel;
                    float worldMaxZ = worldMinZ + pageSizeAtLevel;

                    int idx = px + pz * pagesPerSide;
                    _pages[k][idx] = new VirtualTexturePage
                    {
                        MipLevel = k,
                        PageX = px,
                        PageZ = pz,
                        WorldSize = pageSizeAtLevel,
                        BottomLeft  = new Vector3(worldMinX, 0f, worldMinZ),
                        BottomRight = new Vector3(worldMaxX, 0f, worldMinZ),
                        TopLeft     = new Vector3(worldMinX, 0f, worldMaxZ),
                        TopRight    = new Vector3(worldMaxX, 0f, worldMaxZ),
                    };
                }
            }
        }
    }

    /// <summary>
    /// 通过 mip0 的 page 坐标查询指定 mip level 下的 page。
    ///
    /// 输入的 (mip0PageX, mip0PageZ) 是 mip0 下的 page 坐标，
    /// 内部自动右移 k 位转换为 mip level k 下的坐标。
    ///
    /// 例如：GetPage(1, 0, 0) 和 GetPage(1, 1, 0) 返回同一个 page（mip1 下的 (0,0)）。
    /// </summary>
    /// <param name="mipLevel">目标 mip level（0 ~ maxMipLevel）</param>
    /// <param name="mip0PageX">mip0 下的 page X 坐标（0 ~ pageCountPerSide-1）</param>
    /// <param name="mip0PageZ">mip0 下的 page Z 坐标（0 ~ pageCountPerSide-1）</param>
    /// <returns>对应的 VirtualTexturePage，若坐标越界则返回 mip level 最大的 page</returns>
    public VirtualTexturePage GetPage(int mipLevel, int mip0PageX, int mip0PageZ)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);

        // 将 mip0 坐标转换为 mipLevel 下的坐标（右移 k 位，等价于除以 2^k 取整）
        int pageX = mip0PageX >> mipLevel;
        int pageZ = mip0PageZ >> mipLevel;

        int pagesPerSide = _pagesPerSideAtLevel[mipLevel];

        // 边界保护
        pageX = Mathf.Clamp(pageX, 0, pagesPerSide - 1);
        pageZ = Mathf.Clamp(pageZ, 0, pagesPerSide - 1);

        return _pages[mipLevel][pageX + pageZ * pagesPerSide];
    }

    /// <summary>
    /// 通过 mip level 下的原生 page 坐标直接查询 page（不做 mip0 到 mipK 的转换）。
    /// </summary>
    /// <param name="mipLevel">目标 mip level</param>
    /// <param name="pageX">该 mip level 下的 page X 坐标</param>
    /// <param name="pageZ">该 mip level 下的 page Z 坐标</param>
    public VirtualTexturePage GetPageDirect(int mipLevel, int pageX, int pageZ)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);

        int pagesPerSide = _pagesPerSideAtLevel[mipLevel];
        pageX = Mathf.Clamp(pageX, 0, pagesPerSide - 1);
        pageZ = Mathf.Clamp(pageZ, 0, pagesPerSide - 1);

        return _pages[mipLevel][pageX + pageZ * pagesPerSide];
    }

    /// <summary>
    /// 获取指定 mip level 下每边的 page 数量。
    /// </summary>
    public int GetPagesPerSide(int mipLevel)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);
        return _pagesPerSideAtLevel[mipLevel];
    }

    /// <summary>
    /// 获取指定 mip level 下所有 page 的数组（只读引用）。
    /// </summary>
    public VirtualTexturePage[] GetAllPagesAtLevel(int mipLevel)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);
        return _pages[mipLevel];
    }

    /// <summary>
    /// 根据 clipmap 计算出的 mip0 page mip level 数组，更新页表中的活跃 page 集合。
    ///
    /// 遍历所有 mip0 page，根据每个 page 被分配的 mip level，
    /// 将其映射到对应 mip level 下的 page 并标记为活跃。
    /// 同一个高 mip level 的 page 可能被多个 mip0 page 映射到（自动去重）。
    /// </summary>
    /// <param name="pageMipLevels">mip0 page 的 mip level 数组，索引为 [x + z * pageCountPerSide]</param>
    public void UpdateFromClipmapResult(int[] pageMipLevels)
    {
        // 清空所有层级的活跃集合
        for (int k = 0; k <= _maxMipLevel; k++)
            _activePages[k].Clear();

        // 遍历所有 mip0 page，根据其 mip level 映射到对应层级的 page
        for (int pz = 0; pz < _pageCountPerSide; pz++)
        {
            for (int px = 0; px < _pageCountPerSide; px++)
            {
                int mip0Idx = px + pz * _pageCountPerSide;
                int mipLevel = pageMipLevels[mip0Idx];

                // 将 mip0 坐标转换为对应 mip level 下的坐标
                int mipPageX = px >> mipLevel;
                int mipPageZ = pz >> mipLevel;
                int pagesPerSide = _pagesPerSideAtLevel[mipLevel];
                int mipIdx = mipPageX + mipPageZ * pagesPerSide;

                _activePages[mipLevel].Add(mipIdx);
            }
        }
    }

    /// <summary>
    /// 增量更新活跃 page 集合：只更新指定的 mip0 page 列表。
    /// 适用于 clipmap 增量更新后，只有部分 page 的 mip level 发生了变化的场景。
    /// </summary>
    /// <param name="pageMipLevels">完整的 mip0 page mip level 数组</param>
    /// <param name="dirtyFlags">脏标记数组，为 true 的 page 需要更新</param>
    /// <param name="oldMipLevels">更新前的 mip level 数组（用于移除旧的活跃标记）</param>
    public void UpdateFromClipmapResultIncremental(int[] pageMipLevels, bool[] dirtyFlags, int[] oldMipLevels)
    {
        for (int pz = 0; pz < _pageCountPerSide; pz++)
        {
            for (int px = 0; px < _pageCountPerSide; px++)
            {
                int mip0Idx = px + pz * _pageCountPerSide;
                if (!dirtyFlags[mip0Idx])
                    continue;

                int oldMip = oldMipLevels[mip0Idx];
                int newMip = pageMipLevels[mip0Idx];

                if (oldMip == newMip)
                    continue;

                // 添加新的活跃 page
                int newPageX = px >> newMip;
                int newPageZ = pz >> newMip;
                int newPagesPerSide = _pagesPerSideAtLevel[newMip];
                _activePages[newMip].Add(newPageX + newPageZ * newPagesPerSide);

                // 注意：旧的活跃 page 不能简单移除，因为可能还有其他 mip0 page 映射到它
                // 这里保守处理，不移除旧的。如果需要精确移除，需要引用计数机制。
                // 实际使用中，可以定期调用 UpdateFromClipmapResult 做全量同步。
            }
        }
    }

    /// <summary>
    /// 获取指定 mip level 下所有活跃的 page。
    /// </summary>
    /// <param name="mipLevel">目标 mip level</param>
    /// <returns>活跃 page 列表</returns>
    public List<VirtualTexturePage> GetActivePages(int mipLevel)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);
        var result = new List<VirtualTexturePage>(_activePages[mipLevel].Count);
        int pagesPerSide = _pagesPerSideAtLevel[mipLevel];

        foreach (int idx in _activePages[mipLevel])
        {
            result.Add(_pages[mipLevel][idx]);
        }
        return result;
    }

    /// <summary>
    /// 获取所有 mip level 下的活跃 page 总数。
    /// </summary>
    public int GetTotalActivePageCount()
    {
        int total = 0;
        for (int k = 0; k <= _maxMipLevel; k++)
            total += _activePages[k].Count;
        return total;
    }

    /// <summary>
    /// 获取指定 mip level 下的活跃 page 数量。
    /// </summary>
    public int GetActivePageCount(int mipLevel)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);
        return _activePages[mipLevel].Count;
    }

    /// <summary>
    /// 检查指定 mip level 下的某个 page 是否活跃。
    /// </summary>
    /// <param name="mipLevel">目标 mip level</param>
    /// <param name="pageX">该 mip level 下的 page X 坐标</param>
    /// <param name="pageZ">该 mip level 下的 page Z 坐标</param>
    public bool IsPageActive(int mipLevel, int pageX, int pageZ)
    {
        mipLevel = Mathf.Clamp(mipLevel, 0, _maxMipLevel);
        int pagesPerSide = _pagesPerSideAtLevel[mipLevel];
        if (pageX < 0 || pageX >= pagesPerSide || pageZ < 0 || pageZ >= pagesPerSide)
            return false;
        return _activePages[mipLevel].Contains(pageX + pageZ * pagesPerSide);
    }

    /// <summary>
    /// 通过 mip0 坐标查询该 page 当前活跃的 VirtualTexturePage。
    /// 需要传入 clipmap 计算出的 mip level。
    /// </summary>
    /// <param name="mip0PageX">mip0 下的 page X 坐标</param>
    /// <param name="mip0PageZ">mip0 下的 page Z 坐标</param>
    /// <param name="mipLevel">clipmap 为该 mip0 page 分配的 mip level</param>
    public VirtualTexturePage GetActivePage(int mip0PageX, int mip0PageZ, int mipLevel)
    {
        return GetPage(mipLevel, mip0PageX, mip0PageZ);
    }

    /// <summary>mip0 下每边的 page 数量（256）</summary>
    public int PageCountPerSide => _pageCountPerSide;

    /// <summary>最大 mip level（8）</summary>
    public int MaxMipLevel => _maxMipLevel;

    /// <summary>地形世界空间大小</summary>
    public float TerrainSize => _terrainSize;

    /// <summary>mip0 下单个 page 的世界大小</summary>
    public float PageWorldSize => _pageWorldSize;
}
