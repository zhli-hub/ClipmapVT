using UnityEngine;

/// <summary>
/// Geometry Clipmap 单个层级的数据。
///
/// 基于 GPU Gems 2 Chapter 2 的设计：
///   每个层级由以下网格块组成（以摄像机为中心的嵌套环形结构）：
///   - 最内层（Level 0）：一个完整的 (2n+1) x (2n+1) 网格块
///   - 外层（Level 1+）：由 L 形环组成，每个环包含：
///     * 12 个 m x m 的 footprint block（组成环的主体）
///     * 4 个 ring fixup（填补 footprint block 之间的缝隙）
///     * 2 个 interior trim（L 形条带，连接内层与当前层）
///     * 外围退化三角形（连接当前层与外层，消除 T-junction）
///
/// 简化实现：
///   为了清晰和高效，我们将每个层级渲染为一个完整的网格，
///   通过 shader 中的高度采样和过渡混合来实现 LOD。
/// </summary>
public class ClipmapLevel
{
    /// <summary>该层级的索引（0 = 最精细）</summary>
    public int Level { get; private set; }

    /// <summary>该层级的网格缩放因子（2^level）</summary>
    public float Scale { get; private set; }

    /// <summary>该层级网格的 GameObject</summary>
    public GameObject GameObject { get; set; }

    /// <summary>该层级的 MeshFilter</summary>
    public MeshFilter MeshFilter { get; set; }

    /// <summary>该层级的 MeshRenderer</summary>
    public MeshRenderer MeshRenderer { get; set; }

    /// <summary>该层级的 MaterialPropertyBlock（用于设置每层级参数）</summary>
    public MaterialPropertyBlock PropertyBlock { get; set; }

    /// <summary>
    /// 该层级裁剪区域的世界空间中心（跟随摄像机，snap 到网格）。
    /// GPU Gems 2 中要求每个层级的中心 snap 到该层级的网格间距。
    /// </summary>
    public Vector2 SnappedCenter { get; set; }

    /// <summary>
    /// 该层级的网格间距（世界单位）。
    /// Level k 的间距 = baseGridSpacing * 2^k
    /// </summary>
    public float GridSpacing { get; private set; }

    /// <summary>
    /// Interior trim 的方向标记。
    /// 由于内层的 snap 粒度是外层的一半，内层中心相对外层中心
    /// 可能偏移 (0,0), (1,0), (0,1), (1,1) 个外层网格间距。
    /// 这决定了 L 形 trim 的朝向。
    /// 0 = 左下, 1 = 右下, 2 = 左上, 3 = 右上
    /// </summary>
    public int TrimDirection { get; set; }

    public ClipmapLevel(int level, float baseGridSpacing)
    {
        Level = level;
        Scale = 1 << level; // 2^level
        GridSpacing = baseGridSpacing * Scale;
        PropertyBlock = new MaterialPropertyBlock();
    }
}
