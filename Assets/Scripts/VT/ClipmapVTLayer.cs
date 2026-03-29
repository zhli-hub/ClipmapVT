using UnityEngine;

/// <summary>
/// Clipmap 虚拟纹理的单个 Page 数据。
///
/// 每个 Page 属于某个 Clipmap Layer（对应一个 mip level），
/// 记录其在虚拟纹理中的全局坐标 (gx, gy)，
/// 以及在物理纹理中的缓存位置（由 PhysicalTile 引用提供）。
/// </summary>
public class ClipmapVTPage
{
    /// <summary>
    /// 该 page 在虚拟纹理中的全局 X 坐标（以该 mip level 的 page 为单位）。
    /// 例如 mip0 下虚拟纹理有 1024 个 page，则 gx 范围 [0, 1023]。
    /// mip1 下有 512 个 page，则 gx 范围 [0, 511]。
    /// </summary>
    public int gx;

    /// <summary>
    /// 该 page 在虚拟纹理中的全局 Y 坐标。
    /// </summary>
    public int gy;

    /// <summary>
    /// 该 page 所属的 mip level（0 = 最高精度）。
    /// </summary>
    public int mipLevel;

    /// <summary>
    /// 该 page 在物理纹理中对应的 Tile 引用。
    /// 为 null 表示尚未分配物理缓存。
    /// </summary>
    public VTPhysicalTexture.Tile physTile;

    /// <summary>
    /// 加载状态标记。
    /// </summary>
    public byte loadFlag = FLAG_NONE;

    /// <summary>未加载</summary>
    public const byte FLAG_NONE = 0;
    /// <summary>加载中（已加入队列，等待渲染）</summary>
    public const byte FLAG_LOADING = 1;
    /// <summary>已加载（物理纹理中已有有效数据）</summary>
    public const byte FLAG_LOADED = 2;

    public override string ToString()
    {
        return $"ClipmapVTPage(mip={mipLevel}, g=({gx},{gy}), loaded={loadFlag})";
    }
}

/// <summary>
/// Clipmap 虚拟纹理的单个层级（Layer）。
///
/// 每个 Layer 对应一个 mip level，包含固定数量（pagePerLayer × pagePerLayer）的 Page 网格。
/// 所有层的 page 数量相同，但每个 page 覆盖的虚拟纹理像素范围不同：
///   - Layer 0 (mip 0): 每个 page 覆盖 pagePixelSize 个像素
///   - Layer k (mip k): 每个 page 覆盖 pagePixelSize * 2^k 个像素
///
/// 使用环形缓冲区（Toroidal Addressing）实现 page 的循环复用：
///   - rectOffset 记录环形缓冲区的偏移指针
///   - 通过 (localIndex + rectOffset) % pagePerLayer 实现循环寻址
///   - 相机移动时，只有超出旧窗口的 page 需要更新
/// </summary>
public class ClipmapVTLayer
{
    /// <summary>该层对应的 mip level</summary>
    public int mipLevel;

    /// <summary>
    /// 该层每个 page 覆盖的虚拟纹理像素大小。
    /// pixelSize = pagePixelSize << mipLevel
    /// </summary>
    public int pixelSize;

    /// <summary>
    /// 该层的 page 数组，大小固定为 pagePerLayer * pagePerLayer。
    /// 使用一维数组存储，索引为 [localX + localY * pagePerLayer]。
    /// </summary>
    public ClipmapVTPage[] pages;

    /// <summary>
    /// 环形缓冲区偏移指针。
    /// 当相机移动导致 page 窗口滚动时，rectOffset 累加偏移量。
    /// 通过 (localIndex + rectOffset) % pagePerLayer 实现循环寻址，
    /// 使得废弃的 page 被镜像到新位置复用。
    /// </summary>
    public Vector2Int rectOffset;

    /// <summary>
    /// 上一帧该层覆盖的虚拟纹理 page 范围。
    /// x, y = 左下角全局 page 坐标 (layerMinX, layerMinY)
    /// width, height = 右上角全局 page 坐标 (layerMaxX, layerMaxY)
    /// 注意：这里 width/height 存的是 max 坐标而非尺寸，与文档一致。
    /// </summary>
    public RectInt prevRectXY;

    /// <summary>
    /// 初始化该层的所有 page。
    /// </summary>
    /// <param name="mipLevel">该层的 mip level</param>
    /// <param name="pagePixelSize">mip0 下单个 page 的像素大小</param>
    /// <param name="pagePerLayer">每层每边的 page 数量</param>
    public ClipmapVTLayer(int mipLevel, int pagePixelSize, int pagePerLayer)
    {
        this.mipLevel = mipLevel;
        this.pixelSize = pagePixelSize << mipLevel;
        this.rectOffset = Vector2Int.zero;
        this.prevRectXY = new RectInt(0, 0, 0, 0);

        int totalPages = pagePerLayer * pagePerLayer;
        pages = new ClipmapVTPage[totalPages];
        for (int i = 0; i < totalPages; i++)
        {
            pages[i] = new ClipmapVTPage
            {
                gx = 0,
                gy = 0,
                mipLevel = mipLevel,
                physTile = null,
                loadFlag = ClipmapVTPage.FLAG_NONE
            };
        }
    }
}