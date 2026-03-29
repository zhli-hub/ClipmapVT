using UnityEngine;

/// <summary>
/// 虚拟纹理的单个 Page 数据。
///
/// 每个 Page 属于某个 mip level，拥有该 mip level 下的 page 坐标 (PageX, PageZ)，
/// 以及该 page 在世界空间中覆盖的矩形区域（四个顶点）。
///
/// 不同 mip level 的 page 覆盖范围不同：
///   - Mip 0: 4×4 世界单位
///   - Mip 1: 8×8 世界单位
///   - Mip k: (4 * 2^k) × (4 * 2^k) 世界单位
/// </summary>
public struct VirtualTexturePage
{
    /// <summary>
    /// 该 page 所属的 mip level（0 = 最高精度）
    /// </summary>
    public int MipLevel;

    /// <summary>
    /// 该 page 在其 mip level 下的 X 坐标（列号）。
    /// Mip k 下每边有 pageCountPerSide / 2^k 个 page。
    /// </summary>
    public int PageX;

    /// <summary>
    /// 该 page 在其 mip level 下的 Z 坐标（行号）。
    /// </summary>
    public int PageZ;

    /// <summary>
    /// 世界空间矩形 —— 左下角（X 最小，Z 最小）
    /// </summary>
    public Vector3 BottomLeft;

    /// <summary>
    /// 世界空间矩形 —— 右下角（X 最大，Z 最小）
    /// </summary>
    public Vector3 BottomRight;

    /// <summary>
    /// 世界空间矩形 —— 左上角（X 最小，Z 最大）
    /// </summary>
    public Vector3 TopLeft;

    /// <summary>
    /// 世界空间矩形 —— 右上角（X 最大，Z 最大）
    /// </summary>
    public Vector3 TopRight;

    /// <summary>
    /// 该 page 在世界空间中的边长（pageWorldSize * 2^mipLevel）
    /// </summary>
    public float WorldSize;

    public override string ToString()
    {
        return $"Page(mip={MipLevel}, id=({PageX},{PageZ}), worldSize={WorldSize}, " +
               $"BL={BottomLeft}, TR={TopRight})";
    }
}
