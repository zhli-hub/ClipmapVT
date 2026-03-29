using UnityEngine;
using UnityEngine.Experimental.Rendering;
using System.Collections.Generic;

/// <summary>
/// 虚拟纹理物理纹理管理器。
///
/// 管理 Physical Texture（TextureArray 格式的 RenderTexture），
/// 将其划分为固定大小的 Tile 网格，通过空闲栈实现 Tile 分配与回收。
///
/// 所有 Clipmap Layer 共享统一的物理纹理缓存池。
/// Clipmap 滚动更新时，滚出窗口的 Page 回收物理 Tile 到空闲栈，
/// 滚入窗口的 Page 从空闲栈取 Tile，天然保证数量对等。
///
/// 物理纹理采用 Texture2DArray 格式，每个 slice 是一张完整的 2D 纹理，
/// 内部按 tileCountX × tileCountY 划分为 Tile 网格。
/// </summary>
public class VTPhysicalTexture
{
    /// <summary>
    /// 物理纹理中的单个 Tile。
    ///
    /// 每个 Tile 在初始化时就被分配了固定的位置（rect）和 slice 索引（depth），
    /// 分配/回收只改变 Tile 与 Page 的绑定关系，不改变 Tile 的物理位置。
    /// </summary>
    public class Tile
    {
        /// <summary>
        /// 该 Tile 在物理纹理中的像素矩形。
        /// x, y = 左下角像素坐标
        /// z, w = 宽度和高度（= tilePixelSize）
        /// </summary>
        public Vector4 rect;

        /// <summary>
        /// 该 Tile 所在的 TextureArray slice 索引。
        /// </summary>
        public byte depth;

        /// <summary>
        /// 当前缓存的 ClipmapVTPage 引用。
        /// 为 null 表示该 Tile 空闲。
        /// </summary>
        public ClipmapVTPage cachePage;

        /// <summary>该 Tile 当前缓存内容对应的 mip level（-1 表示无缓存）</summary>
        public int cachedMip = -1;

        /// <summary>该 Tile 当前缓存内容对应的全局 X 坐标</summary>
        public int cachedGx = -1;

        /// <summary>该 Tile 当前缓存内容对应的全局 Y 坐标</summary>
        public int cachedGy = -1;

        /// <summary>
        /// 将该 Tile 分配给新的 Page。
        /// 调用前应确保 Tile 已被回收（cachePage == null）。
        /// </summary>
        /// <param name="page">要缓存的新 Page</param>
        public void AssignToPage(ClipmapVTPage page)
        {
            cachePage = page;
            page.physTile = this;
        }

        /// <summary>
        /// 清除当前缓存的 Page，重置其加载状态和物理 Tile 引用。
        /// </summary>
        /// <returns>被清除的旧 Page（可能为 null）</returns>
        public ClipmapVTPage ClearCache()
        {
            if (cachePage != null)
            {
                var oldPage = cachePage;
                cachePage.loadFlag = ClipmapVTPage.FLAG_NONE;
                cachePage.physTile = null;
                cachePage = null;
                return oldPage;
            }
            return null;
        }
    }

    /// <summary>物理纹理实际宽度（像素）</summary>
    public int realWidth { get; private set; }

    /// <summary>物理纹理实际高度（像素）</summary>
    public int realHeight { get; private set; }

    /// <summary>X 方向 Tile 数量</summary>
    public int tileCountX { get; private set; }

    /// <summary>Y 方向 Tile 数量</summary>
    public int tileCountY { get; private set; }

    /// <summary>单个 Tile 的像素大小（含 border padding）</summary>
    public int tilePixelSize { get; private set; }

    /// <summary>TextureArray 深度（slice 数量）</summary>
    public int depth { get; private set; }

    /// <summary>物理纹理 RenderTexture 数组（可包含基色、法线等多张）</summary>
    public RenderTexture[] rts { get; private set; }

    /// <summary>所有 Tile 的总数</summary>
    public int totalTileCount { get; private set; }

    /// <summary>Border padding 像素数（防止双线性采样越界）</summary>
    public int borderPadding { get; private set; }

    /// <summary>空闲 Tile 栈，分配时从栈顶取，回收时压入栈顶</summary>
    private Stack<Tile> _freeTiles = new Stack<Tile>();

    /// <summary>当前空闲 Tile 数量</summary>
    public int freeTileCount => _freeTiles.Count;

    /// <summary>
    /// 全局物理 Tile 缓存字典。
    /// Key: (mipLevel, gx, gy)，Value: 缓存了该内容的 Tile。
    /// 用于快速查找物理纹理中是否已有某个 page 的渲染结果，避免重复渲染。
    /// </summary>
    private Dictionary<(int mip, int gx, int gy), Tile> _tileCache = new Dictionary<(int, int, int), Tile>();

    /// <summary>缓存命中次数（调试用）</summary>
    public int cacheHitCount { get; private set; }

    /// <summary>缓存未命中次数（调试用）</summary>
    public int cacheMissCount { get; private set; }

    /// <summary>
    /// 构造物理纹理管理器。
    /// </summary>
    /// <param name="textureSize">物理纹理尺寸（宽高相同）</param>
    /// <param name="arrayDepth">TextureArray 深度（slice 数量）</param>
    /// <param name="pagePixelSize">单个 page 的像素大小（不含 border）</param>
    /// <param name="border">边界 padding 像素数（默认 2）</param>
    /// <param name="rtCount">RenderTexture 数量（1=仅基色，2=基色+法线）</param>
    /// <param name="rtFormat">RenderTexture 格式</param>
    public VTPhysicalTexture(
        int textureSize,
        int arrayDepth,
        int pagePixelSize,
        int border = 2,
        int rtCount = 1,
        GraphicsFormat rtFormat = GraphicsFormat.R8G8B8A8_UNorm)
    {
        this.borderPadding = border;
        // Tile 实际像素大小 = page 像素大小 + 两侧 border
        this.tilePixelSize = pagePixelSize + border * 2;
        this.depth = arrayDepth;

        // 计算 Tile 网格数量
        tileCountX = textureSize / tilePixelSize;
        tileCountY = textureSize / tilePixelSize;

        // 实际纹理尺寸（可能比请求的略小，因为要对齐到 Tile 大小）
        realWidth = tileCountX * tilePixelSize;
        realHeight = tileCountY * tilePixelSize;

        // 初始化所有 Tile 并压入空闲栈
        totalTileCount = 0;
        for (int z = 0; z < depth; z++)
        {
            for (int y = 0; y < tileCountY; y++)
            {
                for (int x = 0; x < tileCountX; x++)
                {
                    var tile = new Tile();
                    tile.rect = new Vector4(
                        x * tilePixelSize,
                        y * tilePixelSize,
                        tilePixelSize,
                        tilePixelSize);
                    tile.depth = (byte)z;
                    _freeTiles.Push(tile);
                    totalTileCount++;
                }
            }
        }

        // 创建 RenderTexture
        CreateRenderTextures(rtCount, rtFormat);

        Debug.Log($"[VTPhysicalTexture] 初始化完成: " +
                  $"纹理 {realWidth}x{realHeight}, " +
                  $"Tile 网格 {tileCountX}x{tileCountY}, " +
                  $"slice 数 {depth}, " +
                  $"总 Tile 数 {totalTileCount}, " +
                  $"Tile 像素大小 {tilePixelSize} (page {pagePixelSize} + border {border}*2)");
    }

    /// <summary>
    /// 创建 TextureArray 格式的 RenderTexture。
    /// </summary>
    private void CreateRenderTextures(int rtCount, GraphicsFormat rtFormat)
    {
        rts = new RenderTexture[rtCount];
        for (int i = 0; i < rtCount; i++)
        {
            var rt = new RenderTexture(realWidth, realHeight, 0, rtFormat);
            rt.dimension = UnityEngine.Rendering.TextureDimension.Tex2DArray;
            rt.volumeDepth = depth;
            rt.filterMode = FilterMode.Bilinear;
            rt.wrapMode = TextureWrapMode.Clamp;
            rt.name = $"VTPhysicalTex_{i}";
            bool created = rt.Create();
            if (!created || !rt.IsCreated())
            {
                Debug.LogError($"[VTPhysicalTexture] RenderTexture 创建失败！" +
                               $"尺寸 {realWidth}x{realHeight}, depth={depth}, format={rtFormat}。" +
                               $"可能是显存不足或超过平台限制。");
            }
            rts[i] = rt;
        }
    }

    /// <summary>
    /// 尝试从缓存字典中复用已有的物理 Tile。
    /// 如果物理纹理中已有 (mip, gx, gy) 对应的渲染结果，
    /// 直接将该 Tile 重新绑定到 page，无需重新渲染。
    /// </summary>
    /// <param name="page">需要分配物理 Tile 的 Page</param>
    /// <returns>true 表示缓存命中，已复用；false 表示未命中，需要走正常分配流程</returns>
    public bool TryReuseTile(ClipmapVTPage page)
    {
        var key = (page.mipLevel, page.gx, page.gy);
        if (_tileCache.TryGetValue(key, out var cachedTile))
        {
            // 缓存命中：该 Tile 的物理纹理内容仍然有效
            // 将 Tile 重新绑定到当前 page
            cachedTile.cachePage = page;
            page.physTile = cachedTile;
            page.loadFlag = ClipmapVTPage.FLAG_LOADED;
            cacheHitCount++;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 从空闲栈中分配一个物理 Tile 给指定 Page。
    /// 调用前应确保空闲栈中有可用 Tile（通过 RecycleTile 回收滚出窗口的 Page）。
    /// 分配后会将新的 (mip, gx, gy) → Tile 映射写入缓存字典。
    /// </summary>
    /// <param name="page">需要分配物理 Tile 的 Page</param>
    /// <returns>true 表示分配成功，false 表示空闲栈为空</returns>
    public bool AllocTile(ClipmapVTPage page)
    {
        if (_freeTiles.Count == 0)
        {
#if UNITY_EDITOR
            Debug.LogError("[VTPhysicalTexture] 空闲栈为空，无法分配 Tile！" +
                           "请确保滚出窗口的 Page 已先回收物理 Tile。");
#endif
            return false;
        }

        var tile = _freeTiles.Pop();

        // 分配给新 Page
        tile.AssignToPage(page);

        // 记录缓存坐标并写入字典
        tile.cachedMip = page.mipLevel;
        tile.cachedGx = page.gx;
        tile.cachedGy = page.gy;
        _tileCache[(page.mipLevel, page.gx, page.gy)] = tile;

        cacheMissCount++;
        return true;
    }

    /// <summary>
    /// 回收物理 Tile 到空闲栈。
    /// 清除 Tile 与 Page 的绑定关系，并从缓存字典中移除。
    /// </summary>
    /// <param name="tile">要回收的 Tile</param>
    public void RecycleTile(Tile tile)
    {
        if (tile == null) return;

        // 从缓存字典中移除
        if (tile.cachedMip >= 0)
        {
            _tileCache.Remove((tile.cachedMip, tile.cachedGx, tile.cachedGy));
        }

        // 清除 Page 绑定
        tile.ClearCache();

        // 重置缓存坐标
        tile.cachedMip = -1;
        tile.cachedGx = -1;
        tile.cachedGy = -1;

        // 压入空闲栈
        _freeTiles.Push(tile);
    }

    /// <summary>
    /// 重置缓存统计计数器（调试用）。
    /// </summary>
    public void ResetCacheStats()
    {
        cacheHitCount = 0;
        cacheMissCount = 0;
    }

    /// <summary>
    /// 获取 Tile 在物理纹理中的 Tile 索引坐标（不是像素坐标）。
    /// </summary>
    /// <param name="tile">目标 Tile</param>
    /// <param name="tileX">Tile X 索引</param>
    /// <param name="tileY">Tile Y 索引</param>
    public void GetTileIndex(Tile tile, out int tileX, out int tileY)
    {
        tileX = (int)(tile.rect.x / tilePixelSize);
        tileY = (int)(tile.rect.y / tilePixelSize);
    }

    /// <summary>
    /// 释放所有 GPU 资源。
    /// </summary>
    public void Release()
    {
        if (rts != null)
        {
            for (int i = 0; i < rts.Length; i++)
            {
                if (rts[i] != null)
                {
                    rts[i].Release();
                    if (Application.isPlaying)
                        Object.Destroy(rts[i]);
                    else
                        Object.DestroyImmediate(rts[i]);
                    rts[i] = null;
                }
            }
            rts = null;
        }
    }

    /// <summary>
    /// 获取 border padding 相关的 UV 缩放和偏移参数。
    /// 用于渲染 Page 时扩大 UV 范围，以及采样时缩小 UV 范围。
    ///
    /// scalePadding = (pagePixelSize + border*2) / pagePixelSize
    /// offsetPadding = border / (pagePixelSize + border*2)
    /// </summary>
    /// <param name="pagePixelSize">不含 border 的 page 像素大小</param>
    /// <param name="scalePadding">UV 缩放系数</param>
    /// <param name="offsetPadding">UV 偏移系数</param>
    public void GetPaddingParams(int pagePixelSize, out float scalePadding, out float offsetPadding)
    {
        scalePadding = (float)tilePixelSize / pagePixelSize;
        offsetPadding = (float)borderPadding / tilePixelSize;
    }
}