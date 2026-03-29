using UnityEngine;

/// <summary>
/// Clipmap Page Mip Level 可视化组件
///
/// 功能：
///   1. 将所有 page 的 mip level 渲染为一张热力图 Texture2D，贴在地形平面上（全局视图）
///   2. 在摄像机附近的 page 上用 Gizmo 绘制带 mip level 数字标签的方块（近距离精细视图）
///
/// 使用方式：
///   将此组件挂载到与 ClipmapPageLevelCalculator 相同的 GameObject 上，
///   或通过 Inspector 指定 calculator 引用。
///   运行后会自动在场景中生成一个地形平面用于显示热力图。
/// </summary>

[RequireComponent(typeof(ClipmapPageLevelCalculator))]
[ExecuteInEditMode]
public class ClipmapPageVisualizer : MonoBehaviour
{
    [Header("热力图设置")]
    [Tooltip("是否在地形平面上显示 mip level 热力图")]
    public bool showHeatmap = true;

    [Tooltip("热力图平面的 Y 轴高度")]
    public float heatmapY = -0.1f;

    [Header("Gizmo 标签设置")]
    [Tooltip("是否在 Scene 视图中绘制 page 方块和 mip level 标签")]
    public bool showGizmoLabels = true;

    [Tooltip("在摄像机周围绘制标签的 page 半径范围（以 page 数量计）")]
    public int labelDrawRadius = 8;

    // mip level 对应颜色（Level 0 绿色 → Level 8 紫色）
    private static readonly Color[] MipColors =
    {
        new Color(0.00f, 1.00f, 0.00f), // Level 0 - 绿
        new Color(0.30f, 0.90f, 0.00f), // Level 1
        new Color(0.60f, 0.80f, 0.00f), // Level 2
        new Color(0.90f, 0.70f, 0.00f), // Level 3 - 黄
        new Color(1.00f, 0.50f, 0.00f), // Level 4 - 橙
        new Color(1.00f, 0.25f, 0.00f), // Level 5
        new Color(1.00f, 0.00f, 0.00f), // Level 6 - 红
        new Color(0.80f, 0.00f, 0.30f), // Level 7
        new Color(0.50f, 0.00f, 0.60f), // Level 8 - 紫
    };

    private ClipmapPageLevelCalculator _calculator;
    private Texture2D _heatmapTex;
    private GameObject _heatmapPlane;
    private Material _heatmapMat;

    private void Awake()
    {
        _calculator = GetComponent<ClipmapPageLevelCalculator>();
    }

    private void Start()
    {
        if (showHeatmap)
            CreateHeatmapPlane();
    }

    private void Update()
    {
        if (showHeatmap && _heatmapTex != null)
            RefreshHeatmap();
    }

    // ─────────────────────────────────────────────
    // 热力图
    // ─────────────────────────────────────────────

    /// <summary>
    /// 创建用于显示热力图的地形平面 GameObject。
    /// </summary>
    private void CreateHeatmapPlane()
    {
        int size = _calculator.PageCountPerSide;

        // 创建纹理（每像素对应一个 page）
        _heatmapTex = new Texture2D(size, size, TextureFormat.RGB24, false)
        {
            filterMode = FilterMode.Point,
            wrapMode   = TextureWrapMode.Clamp,
            name       = "ClipmapHeatmap"
        };

        // 创建平面
        _heatmapPlane = GameObject.CreatePrimitive(PrimitiveType.Plane);
        _heatmapPlane.name = "ClipmapHeatmapPlane";
        Destroy(_heatmapPlane.GetComponent<Collider>());

        // 缩放：Unity Plane 默认 10×10 单位，需要缩放到地形大小
        float scale = _calculator.terrainSize / 10f;
        _heatmapPlane.transform.position = new Vector3(
            _calculator.terrainSize * 0.5f,
            heatmapY,
            _calculator.terrainSize * 0.5f);
        _heatmapPlane.transform.localScale = new Vector3(scale, 1f, scale);

        // 创建材质
        _heatmapMat = new Material(Shader.Find("Unlit/Texture"))
        {
            mainTexture = _heatmapTex
        };
        _heatmapPlane.GetComponent<Renderer>().material = _heatmapMat;
    }

    /// <summary>
    /// 将当前 mip level 数据写入热力图纹理。
    /// </summary>
    private void RefreshHeatmap()
    {
        int size = _calculator.PageCountPerSide;
        int[] levels = _calculator.GetAllPageMipLevels();
        int maxMip = _calculator.MaxMipLevel;

        Color[] pixels = new Color[size * size];
        for (int pz = 0; pz < size; pz++)
        {
            // Texture2D 的 y=0 在 UV 底部，对应 Unity Plane 的 Z 轴正方向（远端）
            // 而 _pageMipLevels 的 pz=0 对应世界 Z=0（近端），因此需要翻转 Z 轴
            int texY = (size - 1) - pz;
            for (int px = 0; px < size; px++)
            {
                // Unity Plane 的 UV X 方向与世界 X 轴方向相反，因此需要翻转 X 轴
                int texX = (size - 1) - px;
                int mip = levels[px + pz * size];
                pixels[texX + texY * size] = GetMipColor(mip, maxMip);
            }
        }

        _heatmapTex.SetPixels(pixels);
        _heatmapTex.Apply();
    }

    // ─────────────────────────────────────────────
    // Gizmo 标签（Scene 视图）
    // ─────────────────────────────────────────────

#if UNITY_EDITOR
    private void OnDrawGizmos()
    {
        // if (!Application.isPlaying) return;
        if (!showGizmoLabels) return;
        if (_calculator == null) return;

        Camera cam = _calculator.targetCamera;
        if (cam == null) return;

        float pageSize = _calculator.pageWorldSize;
        int pageCount = _calculator.PageCountPerSide;
        int maxMip = _calculator.MaxMipLevel;

        // 摄像机在 page 坐标系下的位置
        Vector3 camPos = cam.transform.position;
        int camPX = Mathf.FloorToInt(camPos.x / pageSize);
        int camPZ = Mathf.FloorToInt(camPos.z / pageSize);

        int r = labelDrawRadius;
        int minX = Mathf.Max(0, camPX - r);
        int maxX = Mathf.Min(pageCount - 1, camPX + r);
        int minZ = Mathf.Max(0, camPZ - r);
        int maxZ = Mathf.Min(pageCount - 1, camPZ + r);

        for (int pz = minZ; pz <= maxZ; pz++)
        {
            for (int px = minX; px <= maxX; px++)
            {
                int mip = _calculator.GetPageMipLevel(px, pz);
                Color col = GetMipColor(mip, maxMip);

                // page 中心世界坐标
                float wx = (px + 0.5f) * pageSize;
                float wz = (pz + 0.5f) * pageSize;
                Vector3 center = new Vector3(wx, 0f, wz);

                // 绘制半透明填充方块
                Gizmos.color = new Color(col.r, col.g, col.b, 0.35f);
                Gizmos.DrawCube(center, new Vector3(pageSize * 0.95f, 0.05f, pageSize * 0.95f));

                // 绘制边框
                Gizmos.color = new Color(col.r, col.g, col.b, 0.9f);
                Gizmos.DrawWireCube(center, new Vector3(pageSize, 0.05f, pageSize));

                // 绘制 mip level 数字标签
                UnityEditor.Handles.color = Color.white;
                UnityEditor.Handles.Label(
                    center + Vector3.up * 0.1f,
                    mip.ToString(),
                    GetLabelStyle(col));
            }
        }
    }

    /// <summary>
    /// 根据 mip level 颜色生成对应的 GUIStyle 标签样式。
    /// </summary>
    private static GUIStyle GetLabelStyle(Color bgColor)
    {
        var style = new GUIStyle(UnityEditor.EditorStyles.boldLabel)
        {
            alignment = TextAnchor.MiddleCenter,
            fontSize   = 11,
            normal     = { textColor = Color.white }
        };
        return style;
    }
#endif

    // ─────────────────────────────────────────────
    // 工具方法
    // ─────────────────────────────────────────────

    private static Color GetMipColor(int mip, int maxMip)
    {
        if (mip < MipColors.Length)
            return MipColors[mip];

        // 超出预设颜色范围时，按比例插值
        float t = maxMip > 0 ? (float)mip / maxMip : 0f;
        return Color.Lerp(MipColors[0], MipColors[MipColors.Length - 1], t);
    }

    private void OnDestroy()
    {
        if (_heatmapPlane != null)
            Destroy(_heatmapPlane);
        if (_heatmapTex != null)
            Destroy(_heatmapTex);
        if (_heatmapMat != null)
            Destroy(_heatmapMat);
    }
}
