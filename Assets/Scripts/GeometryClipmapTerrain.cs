using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// Geometry Clipmap 地形渲染器 —— 核心管理器。
///
/// 基于 GPU Gems 2 Chapter 2 "Terrain Rendering Using GPU-Based Geometry Clipmaps"
/// (Arul Asirvatham & Hugues Hoppe) 实现。
///
/// 核心原理：
///   地形被组织为一系列以摄像机为中心的嵌套正方形网格层级（Clipmap Levels）。
///   每个层级的网格分辨率相同（gridSize x gridSize 个顶点），但覆盖的世界空间范围翻倍。
///   - Level 0（最精细）：覆盖摄像机附近的小区域，网格间距最小
///   - Level N（最粗糙）：覆盖整个地形，网格间距最大
///
///   每帧根据摄像机位置：
///   1. 将每个层级的中心 snap 到该层级的网格间距（避免顶点游泳/闪烁）
///   2. 通过 MaterialPropertyBlock 将 snapped center 传递给 shader
///   3. Shader 在顶点着色器中采样高度图（Vertex Texture Fetch），设置顶点高度
///   4. 在层级边界的过渡区域（Transition Region）混合相邻层级的高度值，消除接缝
///
/// 网格结构：
///   - Level 0：完整的 gridSize x gridSize 网格
///   - Level 1+：环形网格（中心挖空，被更精细的内层覆盖）
///
/// 使用方式：
///   1. 将此组件挂载到空 GameObject 上
///   2. 在 Inspector 中设置高度图纹理和地形参数
///   3. 运行即可看到 Clipmap 地形
/// </summary>
[ExecuteInEditMode]
public class GeometryClipmapTerrain : MonoBehaviour
{
    [Header("地形参数")]
    [Tooltip("地形世界空间大小（正方形边长）")]
    public float terrainSize = 1024f;

    [Tooltip("地形最大高度（世界单位）")]
    public float heightScale = 100f;

    [Tooltip("高度图纹理（R16 或 R32F 格式，灰度图也可）")]
    public Texture2D heightMap;

    [Header("Clipmap 参数")]
    [Tooltip("每个层级每边的顶点数（建议奇数，如 65, 129, 257）")]
    public int gridSize = 65;

    [Tooltip("Clipmap 层级数量（包含 Level 0）")]
    public int levelCount = 6;

    [Tooltip("Level 0 的网格间距（世界单位）。Level k 的间距 = baseGridSpacing * 2^k")]
    public float baseGridSpacing = 1f;

    [Tooltip("过渡区域宽度（以网格格子数计，用于层级边界的平滑过渡）")]
    public int transitionWidth = 4;

    [Header("渲染")]
    [Tooltip("地形材质（使用 Clipmap/TerrainLit shader）")]
    public Material terrainMaterial;

    [Header("摄像机")]
    [Tooltip("跟随的目标摄像机（为空则使用 Main Camera）")]
    public Camera targetCamera;

    [Header("程序化高度图")]
    [Tooltip("如果未指定高度图，运行时自动生成程序化高度图")]
    public bool autoGenerateHeightMap = true;

    [Tooltip("程序化高度图分辨率")]
    public int proceduralHeightMapSize = 512;

    [Tooltip("程序化高度图噪声频率")]
    public float proceduralFrequency = 0.005f;

    [Tooltip("程序化高度图噪声八度数")]
    public int proceduralOctaves = 6;

    [Header("调试")]
    [Tooltip("显示 LOD 层级颜色")]
    public bool showLODColors = false;

    [Tooltip("显示线框")]
    public bool showWireframe = false;

    // ─── 内部状态 ───
    private ClipmapLevel[] _levels;
    private Mesh _fullGridMesh;
    private Mesh _ringGridMesh;
    private bool _initialized;
    private Texture2D _generatedHeightMap; // 运行时生成的高度图（需要手动释放）

    // Shader 属性 ID 缓存
    private static readonly int _ID_LevelScale = Shader.PropertyToID("_LevelScale");
    private static readonly int _ID_SnappedCenter = Shader.PropertyToID("_SnappedCenter");
    private static readonly int _ID_LevelIndex = Shader.PropertyToID("_LevelIndex");
    private static readonly int _ID_TransitionWidth = Shader.PropertyToID("_TransitionWidth");
    private static readonly int _ID_GridHalfSize = Shader.PropertyToID("_GridHalfSize");
    private static readonly int _ID_HeightMap = Shader.PropertyToID("_HeightMap");
    private static readonly int _ID_HeightScale = Shader.PropertyToID("_HeightScale");
    private static readonly int _ID_TerrainSize = Shader.PropertyToID("_TerrainSize");
    private static readonly int _ID_ShowLODColors = Shader.PropertyToID("_ShowLODColors");
    private static readonly int _ID_Wireframe = Shader.PropertyToID("_Wireframe");

    private void OnEnable()
    {
        Initialize();
    }

    private void OnDisable()
    {
        Cleanup();
    }

    private void Update()
    {
        if (!_initialized) return;
        if (targetCamera == null)
        {
            targetCamera = Camera.main;
            if (targetCamera == null) return;
        }

        UpdateClipmapLevels();
        UpdateMaterialProperties();
    }

    /// <summary>
    /// 初始化 Clipmap 地形系统：生成网格、创建层级 GameObject。
    /// </summary>
    private void Initialize()
    {
        Cleanup();

        if (targetCamera == null)
            targetCamera = Camera.main;

        // 创建默认材质（如果未指定）
        if (terrainMaterial == null)
        {
            Shader shader = Shader.Find("Clipmap/TerrainLit");
            if (shader != null)
            {
                terrainMaterial = new Material(shader);
                terrainMaterial.name = "ClipmapTerrainMaterial";
            }
            else
            {
                Debug.LogError("[GeometryClipmapTerrain] 找不到 Clipmap/TerrainLit shader！请确保 shader 文件存在。");
                return;
            }
        }

        // 如果没有指定高度图，自动生成程序化高度图
        if (heightMap == null && autoGenerateHeightMap)
        {
            _generatedHeightMap = HeightMapGenerator.GeneratePerlinHeightMap(
                proceduralHeightMapSize,
                proceduralFrequency,
                proceduralOctaves);
            heightMap = _generatedHeightMap;
            Debug.Log($"[GeometryClipmapTerrain] 已自动生成 {proceduralHeightMapSize}x{proceduralHeightMapSize} 程序化高度图");
        }

        // 设置材质全局参数
        if (heightMap != null)
            terrainMaterial.SetTexture(_ID_HeightMap, heightMap);
        terrainMaterial.SetFloat(_ID_HeightScale, heightScale);
        terrainMaterial.SetFloat(_ID_TerrainSize, terrainSize);

        // 生成共享网格
        // Level 0 使用完整网格，Level 1+ 使用环形网格
        _fullGridMesh = ClipmapMeshGenerator.GenerateFullGridWithTransition(gridSize, baseGridSpacing, transitionWidth);
        _ringGridMesh = ClipmapMeshGenerator.GenerateRingGridWithTransition(gridSize, baseGridSpacing, transitionWidth);

        // 创建各层级
        _levels = new ClipmapLevel[levelCount];

        for (int i = 0; i < levelCount; i++)
        {
            ClipmapLevel level = new ClipmapLevel(i, baseGridSpacing);

            // 创建 GameObject
            GameObject go = new GameObject($"ClipmapLevel_{i}");
            go.transform.SetParent(transform);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;

            // 所有层级使用相同的 localScale = 1
            // 缩放在 shader 中通过 _LevelScale 参数实现
            go.transform.localScale = Vector3.one;

            // 添加 MeshFilter 和 MeshRenderer
            MeshFilter mf = go.AddComponent<MeshFilter>();
            MeshRenderer mr = go.AddComponent<MeshRenderer>();

            // Level 0 用完整网格，其余用环形网格
            mf.sharedMesh = (i == 0) ? _fullGridMesh : _ringGridMesh;

            mr.sharedMaterial = terrainMaterial;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            mr.receiveShadows = true;

            level.GameObject = go;
            level.MeshFilter = mf;
            level.MeshRenderer = mr;

            _levels[i] = level;
        }

        _initialized = true;
        Debug.Log($"[GeometryClipmapTerrain] 初始化完成：{levelCount} 个层级，网格 {gridSize}x{gridSize}，基础间距 {baseGridSpacing}");
    }

    /// <summary>
    /// 每帧更新：根据摄像机位置更新每个层级的 snapped center。
    ///
    /// GPU Gems 2 Section 2.3.2 - Snapping to Grid:
    ///   每个层级的中心必须 snap 到该层级的网格间距的整数倍。
    ///   这确保了：
    ///   1. 摄像机移动时顶点不会产生亚像素级的游泳/闪烁
    ///   2. 相邻层级的网格顶点能正确对齐（外层的每个格子包含内层的 2x2 个格子）
    ///
    ///   Snap 规则：
    ///   Level k 的中心 snap 到 gridSpacing * 2^k 的整数倍。
    ///   但为了确保内外层对齐，实际 snap 到 2 * gridSpacing * 2^k 的整数倍
    ///   （即外层网格间距的整数倍）。
    /// </summary>
    private void UpdateClipmapLevels()
    {
        Vector3 camPos = targetCamera.transform.position;
        float camX = camPos.x;
        float camZ = camPos.z;

        for (int i = 0; i < _levels.Length; i++)
        {
            ClipmapLevel level = _levels[i];

            // Snap 到该层级的网格间距
            // GPU Gems 2: snap 到 2 * gridSpacing（确保与外层对齐）
            float snapInterval = level.GridSpacing * 2f;
            float snappedX = Mathf.Floor(camX / snapInterval + 0.5f) * snapInterval;
            float snappedZ = Mathf.Floor(camZ / snapInterval + 0.5f) * snapInterval;

            level.SnappedCenter = new Vector2(snappedX, snappedZ);

            // 更新 MaterialPropertyBlock
            MaterialPropertyBlock mpb = level.PropertyBlock;
            mpb.SetFloat(_ID_LevelScale, level.Scale);
            mpb.SetVector(_ID_SnappedCenter, new Vector4(snappedX, snappedZ, 0, 0));
            mpb.SetFloat(_ID_LevelIndex, i);
            mpb.SetFloat(_ID_TransitionWidth, transitionWidth);

            float gridHalfSize = (gridSize - 1) * baseGridSpacing * 0.5f * level.Scale;
            mpb.SetFloat(_ID_GridHalfSize, gridHalfSize);

            level.MeshRenderer.SetPropertyBlock(mpb);

            // 更新 Bounds（确保不被错误裁剪）
            // 网格的 bounds 需要包含高度范围
            Bounds bounds = new Bounds(
                new Vector3(snappedX, heightScale * 0.5f, snappedZ),
                new Vector3(gridHalfSize * 2f, heightScale * 1.5f, gridHalfSize * 2f)
            );
            level.MeshFilter.sharedMesh.bounds = bounds;
        }
    }

    /// <summary>
    /// 更新材质的全局属性（调试开关等）。
    /// </summary>
    private void UpdateMaterialProperties()
    {
        if (terrainMaterial == null) return;

        terrainMaterial.SetFloat(_ID_ShowLODColors, showLODColors ? 1f : 0f);
        terrainMaterial.SetFloat(_ID_Wireframe, showWireframe ? 1f : 0f);

        if (heightMap != null)
            terrainMaterial.SetTexture(_ID_HeightMap, heightMap);
        terrainMaterial.SetFloat(_ID_HeightScale, heightScale);
        terrainMaterial.SetFloat(_ID_TerrainSize, terrainSize);
    }

    /// <summary>
    /// 清理所有生成的 GameObject 和资源。
    /// </summary>
    private void Cleanup()
    {
        _initialized = false;

        if (_levels != null)
        {
            for (int i = 0; i < _levels.Length; i++)
            {
                if (_levels[i]?.GameObject != null)
                {
                    if (Application.isPlaying)
                        Destroy(_levels[i].GameObject);
                    else
                        DestroyImmediate(_levels[i].GameObject);
                }
            }
            _levels = null;
        }

        if (_fullGridMesh != null)
        {
            if (Application.isPlaying)
                Destroy(_fullGridMesh);
            else
                DestroyImmediate(_fullGridMesh);
            _fullGridMesh = null;
        }

        if (_ringGridMesh != null)
        {
            if (Application.isPlaying)
                Destroy(_ringGridMesh);
            else
                DestroyImmediate(_ringGridMesh);
            _ringGridMesh = null;
        }

        if (_generatedHeightMap != null)
        {
            if (Application.isPlaying)
                Destroy(_generatedHeightMap);
            else
                DestroyImmediate(_generatedHeightMap);
            _generatedHeightMap = null;
        }
    }

    /// <summary>
    /// 强制重新初始化（参数修改后调用）。
    /// </summary>
    public void Reinitialize()
    {
        Initialize();
    }

    /// <summary>
    /// 获取所有 Clipmap 层级（只读）。
    /// </summary>
    public ClipmapLevel[] Levels => _levels;

    /// <summary>
    /// 获取当前的统计信息。
    /// </summary>
    public string GetStats()
    {
        if (!_initialized || _levels == null)
            return "未初始化";

        int totalVerts = 0;
        int totalTris = 0;

        for (int i = 0; i < _levels.Length; i++)
        {
            Mesh mesh = _levels[i].MeshFilter.sharedMesh;
            if (mesh != null)
            {
                totalVerts += mesh.vertexCount;
                totalTris += mesh.triangles.Length / 3;
            }
        }

        float innerCoverage = (gridSize - 1) * baseGridSpacing;
        float outerCoverage = innerCoverage * (1 << (levelCount - 1));

        return $"层级数: {levelCount}\n" +
               $"网格尺寸: {gridSize}x{gridSize}\n" +
               $"总顶点数: {totalVerts:N0}\n" +
               $"总三角形数: {totalTris:N0}\n" +
               $"Level 0 覆盖范围: {innerCoverage}x{innerCoverage}\n" +
               $"最外层覆盖范围: {outerCoverage}x{outerCoverage}\n" +
               $"基础间距: {baseGridSpacing}";
    }

#if UNITY_EDITOR
    /// <summary>
    /// 在 Scene 视图中可视化各层级的覆盖范围。
    /// </summary>
    private void OnDrawGizmosSelected()
    {
        if (_levels == null) return;

        Color[] levelColors =
        {
            Color.green, Color.cyan, Color.blue,
            Color.yellow, new Color(1f, 0.5f, 0f), Color.red,
            Color.magenta, new Color(0.5f, 0f, 1f), Color.gray
        };

        for (int i = 0; i < _levels.Length; i++)
        {
            ClipmapLevel level = _levels[i];
            float halfSize = (gridSize - 1) * baseGridSpacing * 0.5f * level.Scale;

            Vector3 center = new Vector3(level.SnappedCenter.x, 0f, level.SnappedCenter.y);

            Gizmos.color = levelColors[i % levelColors.Length];
            Gizmos.DrawWireCube(center, new Vector3(halfSize * 2f, 1f, halfSize * 2f));

            // 标注层级编号
            UnityEditor.Handles.color = levelColors[i % levelColors.Length];
            UnityEditor.Handles.Label(
                center + new Vector3(halfSize, 5f, halfSize),
                $"Level {i}\n间距: {level.GridSpacing}\n覆盖: {halfSize * 2f}x{halfSize * 2f}");
        }
    }
#endif
}
