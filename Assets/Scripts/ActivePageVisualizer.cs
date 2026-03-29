using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// 活跃 Page 可视化组件
///
/// 功能：
///   将虚拟纹理页表中所有活跃的 page 在 Scene 视图中可视化。
///   - 不同 mip level 的 page 用不同颜色绘制
///   - 每个 page 显示独立编号（格式：M{mipLevel}:{pageX},{pageZ}）
///   - page 的大小反映其在世界空间中的实际覆盖范围
///
/// 使用方式：
///   将此组件挂载到与 ClipmapPageLevelCalculator 相同的 GameObject 上。
/// </summary>
[RequireComponent(typeof(ClipmapPageLevelCalculator))]
[ExecuteInEditMode]
public class ActivePageVisualizer : MonoBehaviour
{
    [Header("可视化设置")]
    [Tooltip("是否启用活跃 page 可视化")]
    public bool showActivePages = true;

    [Tooltip("绘制平面的 Y 轴高度")]
    public float drawY = 0.05f;

    [Tooltip("填充方块的透明度")]
    [Range(0f, 1f)]
    public float fillAlpha = 0.3f;

    [Tooltip("边框的透明度")]
    [Range(0f, 1f)]
    public float borderAlpha = 0.9f;

    [Tooltip("是否显示 page 编号标签")]
    public bool showLabels = true;

    [Tooltip("标签字体大小")]
    [Range(8, 20)]
    public int labelFontSize = 10;

    [Tooltip("只显示指定 mip level 的 page（-1 表示显示所有层级）")]
    [Range(-1, 8)]
    public int filterMipLevel = -1;

    [Tooltip("标签最大显示距离（世界单位，超过此距离的标签不显示，0 表示不限制）")]
    public float labelMaxDistance = 500f;

    // mip level 对应颜色（Level 0 ~ Level 8）
    private static readonly Color[] MipColors =
    {
        new Color(0.00f, 1.00f, 0.00f), // Level 0 - 绿
        new Color(0.00f, 0.80f, 1.00f), // Level 1 - 青
        new Color(0.20f, 0.40f, 1.00f), // Level 2 - 蓝
        new Color(0.80f, 0.80f, 0.00f), // Level 3 - 黄
        new Color(1.00f, 0.50f, 0.00f), // Level 4 - 橙
        new Color(1.00f, 0.20f, 0.20f), // Level 5 - 红
        new Color(0.90f, 0.00f, 0.60f), // Level 6 - 玫红
        new Color(0.60f, 0.00f, 0.90f), // Level 7 - 紫
        new Color(0.40f, 0.40f, 0.40f), // Level 8 - 灰
    };

    private ClipmapPageLevelCalculator _calculator;

    private void Awake()
    {
        _calculator = GetComponent<ClipmapPageLevelCalculator>();
    }

#if UNITY_EDITOR
    private void OnDrawGizmos()
    {
        if (!showActivePages) return;
        if (_calculator == null) return;

        VirtualTexturePageTable pageTable = _calculator.PageTable;
        if (pageTable == null) return;

        int maxMip = pageTable.MaxMipLevel;

        // 获取 Scene 视图摄像机位置（用于标签距离过滤）
        Camera sceneCam = UnityEditor.SceneView.lastActiveSceneView?.camera;
        Vector3 sceneCamPos = sceneCam != null ? sceneCam.transform.position : Vector3.zero;
        bool hasSceneCam = sceneCam != null;

        // 从最高 mip level 开始绘制（先画大的，再画小的覆盖在上面）
        for (int k = maxMip; k >= 0; k--)
        {
            // 如果设置了过滤，只显示指定层级
            if (filterMipLevel >= 0 && k != filterMipLevel)
                continue;

            List<VirtualTexturePage> activePages = pageTable.GetActivePages(k);
            if (activePages.Count == 0)
                continue;

            Color mipColor = GetMipColor(k);

            foreach (VirtualTexturePage page in activePages)
            {
                // 计算 page 中心世界坐标
                float centerX = (page.BottomLeft.x + page.TopRight.x) * 0.5f;
                float centerZ = (page.BottomLeft.z + page.TopRight.z) * 0.5f;
                Vector3 center = new Vector3(centerX, drawY, centerZ);

                float worldSize = page.WorldSize;

                // 绘制半透明填充方块
                Gizmos.color = new Color(mipColor.r, mipColor.g, mipColor.b, fillAlpha);
                Gizmos.DrawCube(center, new Vector3(worldSize * 0.95f, 0.02f, worldSize * 0.95f));

                // 绘制边框
                Gizmos.color = new Color(mipColor.r, mipColor.g, mipColor.b, borderAlpha);
                Gizmos.DrawWireCube(center, new Vector3(worldSize, 0.02f, worldSize));

                // 绘制编号标签
                if (showLabels)
                {
                    // 距离过滤：太远的标签不显示
                    if (hasSceneCam && labelMaxDistance > 0f)
                    {
                        float dist = Vector3.Distance(sceneCamPos, center);
                        if (dist > labelMaxDistance)
                            continue;
                    }

                    string label = $"M{page.MipLevel}:({page.PageX},{page.PageZ})";
                    UnityEditor.Handles.color = Color.white;
                    UnityEditor.Handles.Label(
                        center + Vector3.up * 0.15f,
                        label,
                        GetLabelStyle(mipColor, k));
                }
            }
        }
    }

    /// <summary>
    /// 根据 mip level 颜色和层级生成对应的 GUIStyle 标签样式。
    /// 高 mip level 的标签字体更大（因为 page 更大）。
    /// </summary>
    private GUIStyle GetLabelStyle(Color bgColor, int mipLevel)
    {
        // 高 mip level 的 page 更大，标签字体也适当增大
        int fontSize = labelFontSize + mipLevel;

        var style = new GUIStyle(UnityEditor.EditorStyles.boldLabel)
        {
            alignment = TextAnchor.MiddleCenter,
            fontSize = fontSize,
            normal = { textColor = bgColor }
        };
        return style;
    }
#endif

    /// <summary>
    /// 获取 mip level 对应的颜色。
    /// </summary>
    private static Color GetMipColor(int mip)
    {
        if (mip >= 0 && mip < MipColors.Length)
            return MipColors[mip];
        return Color.white;
    }
}
