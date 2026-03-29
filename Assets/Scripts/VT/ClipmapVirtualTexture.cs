using UnityEngine;
using UnityEngine.Rendering;
using System.Collections.Generic;

/// <summary>
/// Clipmap 虚拟纹理核心管理器。
///
/// 职责：
/// 1. 初始化所有子系统（Layer、Indirection Texture、Physical Texture）
/// 2. 每帧根据相机位置收集脏页（环形缓冲区滚动），同时回收滚出窗口的物理 Tile
/// 3. 为脏页从空闲栈分配物理 Tile（滚出的 Tile 直接被滚入的 Page 复用）
/// 4. 渲染脏页内容到物理纹理
/// 5. 更新间接表映射
/// 6. 设置全局 Shader 参数
///
/// 参数约定（已确认）：
///   terrainSize = 1024m
///   virtualTextureSize = 131072 px (= 1024m × 128 px/m)
///   pagePixelSize = 128 px
///   pagePerLayer = 16
///   mipCount = 7 (mip 0~6)
///   borderPadding = 2 px
///   物理纹理 = 2048×2048 × 8 slice
/// </summary>
public class ClipmapVirtualTexture : MonoBehaviour
{
    // ==================== 配置参数 ====================

    [Header("地形引用")]
    [Tooltip("关联的地形对象")]
    public Terrain terrain;

    [Header("虚拟纹理参数")]
    [Tooltip("地形世界空间大小（米）")]
    public int terrainSize = 1024;

    [Tooltip("Mip Level 0 每米分辨率（像素/米）")]
    public int pixelsPerMeter = 128;

    [Tooltip("Mip0 下单个 Page 的像素大小")]
    public int pagePixelSize = 128;

    [Tooltip("每层每边的 Page 数量")]
    public int pagePerLayer = 16;

    [Tooltip("Mip 层数")]
    public int mipCount = 7;

    [Tooltip("边界 Padding 像素数")]
    public int borderPadding = 2;

    [Header("物理纹理参数（方案 B）")]
    [Tooltip("物理纹理尺寸")]
    public int physicalTextureSize = 2048;

    [Tooltip("物理纹理 TextureArray 深度")]
    public int physicalArrayDepth = 8;

    [Header("渲染参数")]
    [Tooltip("单帧最大渲染 Page 数量（限制 GPU 负载）")]
    public int maxRenderPagesPerFrame = 256;

    [Tooltip("渲染 Page 内容的材质（留空则自动创建）")]
    public Material renderPageMaterial;

    [Tooltip("高度图纹理（可选，用于 Page 渲染着色）")]
    public Texture2D heightMap;

    [Tooltip("是否强制刷新所有 Page（调试用）")]
    public bool forceUpdate = false;

    [Header("调试可视化")]
    [Tooltip("在 Scene 视图中可视化所有 Page 的线框")]
    public bool showPageGizmos = false;

    [Tooltip("在地形 Shader 中可视化 Page 网格（需要 Shader 支持）")]
    public bool showPageOverlay = false;

    [Tooltip("Page 线框绘制高度偏移（避免与地形重叠）")]
    public float gizmoHeightOffset = 1.0f;

    [Tooltip("调试模式：只更新指定 Mip 层的物理页（-1 = 更新所有层，0~N = 只更新指定 Mip）")]
    [Range(-1, 6)]
    public int debugMipOnly = -1;

    // ==================== 运行时数据 ====================

    /// <summary>虚拟纹理总像素大小</summary>
    private int _virtualTextureSize;

    /// <summary>所有 Clipmap Layer</summary>
    private ClipmapVTLayer[] _layers;

    /// <summary>间接表管理器</summary>
    private VTIndirectionTexture _indirection;

    /// <summary>物理纹理管理器</summary>
    private VTPhysicalTexture _physical;

    /// <summary>等待加载的脏页队列</summary>
    private List<ClipmapVTPage> _dirtyPages = new List<ClipmapVTPage>();

    /// <summary>是否已完成首次初始化</summary>
    private bool _isInit = false;

    /// <summary>是否由代码自动创建的 renderPageMaterial（需要在 Release 时销毁）</summary>
    private bool _autoCreatedMaterial = false;

    /// <summary>Page 可视化材质（自动创建）</summary>
    private Material _pageVisualizeMaterial;

    /// <summary>Terrain 原始材质（用于恢复）</summary>
    private Material _originalTerrainMaterial;

    /// <summary>当前是否处于 Page 可视化模式</summary>
    private bool _isPageOverlayActive = false;

    /// <summary>每层的 Clipmap 区域矩形（像素空间，传给 Shader）</summary>
    private Vector4[] _clipmapLayerRectArray;

    /// <summary>每层的 UV 变换参数（传给 Shader）</summary>
    private Vector4[] _clipmapLayerUVSTArray;

    /// <summary>CommandBuffer 用于渲染 Page 内容</summary>
    private CommandBuffer _cmd;

    /// <summary>实例化渲染的矩阵数组</summary>
    private Matrix4x4[] _renderPageTRS;

    /// <summary>实例化渲染的 UV 变换数据</summary>
    private Vector4[] _renderPageData;

    /// <summary>实例化渲染的物理 Tile NDC 变换数据（xy: 缩放, zw: 平移）</summary>
    private Vector4[] _renderPageTileData;

    /// <summary>按物理纹理 slice 分组的待渲染 Page 列表</summary>
    private List<ClipmapVTPage>[] _physicalUpdateList;

    /// <summary>最大实例化批次大小</summary>
    private const int MAX_RENDER_BATCH = 64;

    // ==================== Shader 属性 ID ====================

    private static readonly int _CLIPMAP_LAYER_RECT_ARRAY = Shader.PropertyToID("_ClipmapLayerRectArray");
    private static readonly int _CLIPMAP_LAYER_UVST_ARRAY = Shader.PropertyToID("_ClipmapLayerUVSTArray");
    private static readonly int _VT_INDIRECT_TEX = Shader.PropertyToID("_VTIndirectTex");
    private static readonly int _VT_PHYSICAL_TEX = Shader.PropertyToID("_VTPhysicalTex");
    private static readonly int _VT_PARAM = Shader.PropertyToID("_VTParam");
    private static readonly int _VT_PHYS_TEX_PARAM = Shader.PropertyToID("_VTPhysTexParam");
    private static readonly int _VT_PADDING_PARAM = Shader.PropertyToID("_VTPaddingParam");
    private static readonly int _VirtualTextureUVTransform = Shader.PropertyToID("_VirtualTextureUVTransform");
    private static readonly int _PhysicalTileTransform = Shader.PropertyToID("_PhysicalTileTransform");

    // ==================== 生命周期 ====================

    private void OnEnable()
    {
        Initialize();
    }

    private void OnDisable()
    {
        Release();
    }

    private void Update()
    {
        if (_layers == null) return;

        // 1. 收集脏页
        CollectDirtyPages();

        // 2. 为脏页分配物理 Tile
        AllocateDirtyPages();

        // 3. 渲染脏页内容到物理纹理
        RenderDirtyPages();

        // 4. 更新间接表
        UpdateIndirectionTexture();

        // 5. 更新全局 Shader 参数
        UpdateShaderParams();
    }

    // ==================== 初始化 ====================

    /// <summary>
    /// 初始化所有子系统。
    /// </summary>
    private void Initialize()
    {
        _virtualTextureSize = terrainSize * pixelsPerMeter;

        // 初始化 Layer
        _layers = new ClipmapVTLayer[mipCount];
        for (int i = 0; i < mipCount; i++)
        {
            _layers[i] = new ClipmapVTLayer(i, pagePixelSize, pagePerLayer);
        }

        // 初始化间接表
        _indirection = new VTIndirectionTexture(pagePerLayer, mipCount);

        // 初始化物理纹理
        _physical = new VTPhysicalTexture(
            textureSize: physicalTextureSize,
            arrayDepth: physicalArrayDepth,
            pagePixelSize: pagePixelSize,
            border: borderPadding,
            rtCount: 1);

        // 初始化渲染相关数据
        _clipmapLayerRectArray = new Vector4[mipCount];
        _clipmapLayerUVSTArray = new Vector4[mipCount];
        _cmd = new CommandBuffer { name = "ClipmapVT" };

        _renderPageTRS = new Matrix4x4[MAX_RENDER_BATCH];
        _renderPageData = new Vector4[MAX_RENDER_BATCH];
        _renderPageTileData = new Vector4[MAX_RENDER_BATCH];
        for (int i = 0; i < MAX_RENDER_BATCH; i++)
            _renderPageTRS[i] = Matrix4x4.identity;

        _physicalUpdateList = new List<ClipmapVTPage>[physicalArrayDepth];
        for (int i = 0; i < physicalArrayDepth; i++)
            _physicalUpdateList[i] = new List<ClipmapVTPage>();

        // 自动创建 renderPageMaterial（如果未手动赋值）
        if (renderPageMaterial == null)
        {
            CreateDefaultRenderPageMaterial();
        }

        _isInit = false;

        int totalPageDemand = pagePerLayer * pagePerLayer * mipCount;
        Debug.Log($"[ClipmapVirtualTexture] 初始化完成: " +
                  $"virtualTextureSize={_virtualTextureSize}, " +
                  $"mipCount={mipCount}, " +
                  $"pagePerLayer={pagePerLayer}, " +
                  $"physicalTextureSize={physicalTextureSize}, " +
                  $"physicalArrayDepth={physicalArrayDepth}, " +
                  $"physicalTiles={_physical.totalTileCount}, " +
                  $"totalPageDemand={totalPageDemand}, " +
                  $"maxRenderPagesPerFrame={maxRenderPagesPerFrame}");

        if (_physical.totalTileCount < totalPageDemand)
        {
            Debug.LogWarning($"[ClipmapVirtualTexture] 物理 Tile 数量({_physical.totalTileCount})不足以覆盖所有 Page 需求({totalPageDemand})，" +
                             $"初始化阶段可能无法一次性加载所有 Page。建议增大 physicalTextureSize 或 physicalArrayDepth。");
        }
    }

    // ==================== 第一步：收集脏页 ====================

    /// <summary>
    /// 根据相机位置收集需要更新的脏页。
    ///
    /// 核心逻辑：
    /// 1. 将相机世界坐标转换为地形 UV [0,1]
    /// 2. 对每个 Layer，计算当前 16×16 窗口在虚拟纹理中的全局 page 范围
    /// 3. 与上一帧的范围对比，找出需要更新的 page（环形缓冲区滚动）
    /// 4. 将脏页加入加载队列
    /// </summary>
    private void CollectDirtyPages()
    {
        if (!terrain) return;

        // 获取相机位置并转换为地形 UV
        Vector3 cameraPos = Camera.main.transform.position;
        Vector3 terrainMin = terrain.transform.position;
        float terrainSizeF = (float)terrainSize;

        Vector2 terrainUV = new Vector2(
            (cameraPos.x - terrainMin.x) / terrainSizeF,
            (cameraPos.z - terrainMin.z) / terrainSizeF);
        terrainUV.x = Mathf.Clamp01(terrainUV.x);
        terrainUV.y = Mathf.Clamp01(terrainUV.y);

        bool anyLayerUpdate = false;

        // 调试模式：只更新指定 mip 层（-1 = 全部，0~N = 只更新对应 mip）
        int layerLoopStart = 0;
        int layerLoopCount = _layers.Length;
        if (debugMipOnly >= 0 && debugMipOnly < _layers.Length)
        {
            layerLoopStart = debugMipOnly;
            layerLoopCount = debugMipOnly + 1;
        }

        for (int i = layerLoopStart; i < layerLoopCount; i++)
        {
            var layer = _layers[i];

            // 计算该层的全局 page 总数
            int blockCount = Mathf.CeilToInt(_virtualTextureSize / (float)layer.pixelSize);

            // 相机在该层的全局 page 坐标
            var curPos = new Vector2Int(
                (int)(terrainUV.x * blockCount),
                (int)(terrainUV.y * blockCount));

            // 计算 16×16 窗口的左下角（居中于相机，并 clamp 到有效范围）
            int layerMinX = Mathf.Clamp(curPos.x - pagePerLayer / 2, 0, blockCount - pagePerLayer);
            int layerMinY = Mathf.Clamp(curPos.y - pagePerLayer / 2, 0, blockCount - pagePerLayer);

            var preRect = layer.prevRectXY;

            // 判断是否需要更新（窗口位置变化 或 强制更新 或 首次初始化）
            if (layerMinX != preRect.x || layerMinY != preRect.y || forceUpdate || !_isInit)
            {
                var pages = layer.pages;
                int layerMaxX = layerMinX + pagePerLayer - 1;
                int layerMaxY = layerMinY + pagePerLayer - 1;

                // 计算偏移量
                int offsetX = layerMinX - preRect.x;
                int offsetY = layerMinY - preRect.y;

                // 首次初始化或强制更新时，刷新所有 page
                if (forceUpdate || !_isInit)
                {
                    offsetX = pagePerLayer;
                    offsetY = pagePerLayer;
                }

                offsetX = Mathf.Clamp(offsetX, -pagePerLayer, pagePerLayer);
                offsetY = Mathf.Clamp(offsetY, -pagePerLayer, pagePerLayer);

                // ---- X 方向滚动 ----
                if (offsetX >= 0)
                {
                    // 向右移动：左侧废弃的 page 镜像到右侧新位置
                    for (int x = 0; x < offsetX; x++)
                    {
                        for (int y = 0; y < pagePerLayer; y++)
                        {
                            int localX = (x + layer.rectOffset.x) % pagePerLayer;
                            int localY = (y + layer.rectOffset.y) % pagePerLayer;
                            if (localX < 0) localX += pagePerLayer;
                            if (localY < 0) localY += pagePerLayer;

                            int pageIndex = localX + localY * pagePerLayer;
                            var p = pages[pageIndex];
                            int newLocalX = pagePerLayer - offsetX + x;
                            p.gx = layerMinX + newLocalX;
                            AddDirtyPage(p);
                        }
                    }
                }
                else
                {
                    // 向左移动：右侧废弃的 page 镜像到左侧新位置
                    for (int x = pagePerLayer + offsetX; x < pagePerLayer; x++)
                    {
                        for (int y = 0; y < pagePerLayer; y++)
                        {
                            int localX = (x + layer.rectOffset.x) % pagePerLayer;
                            int localY = (y + layer.rectOffset.y) % pagePerLayer;
                            if (localX < 0) localX += pagePerLayer;
                            if (localY < 0) localY += pagePerLayer;

                            int pageIndex = localX + localY * pagePerLayer;
                            var p = pages[pageIndex];
                            int newLocalX = x - (pagePerLayer + offsetX);
                            p.gx = layerMinX + newLocalX;
                            AddDirtyPage(p);
                        }
                    }
                }

                // ---- Y 方向滚动 ----
                if (offsetY >= 0)
                {
                    // 向上移动：下方废弃的 page 镜像到上方新位置
                    for (int y = 0; y < offsetY; y++)
                    {
                        for (int x = 0; x < pagePerLayer; x++)
                        {
                            int localX = (x + layer.rectOffset.x) % pagePerLayer;
                            int localY = (y + layer.rectOffset.y) % pagePerLayer;
                            if (localX < 0) localX += pagePerLayer;
                            if (localY < 0) localY += pagePerLayer;

                            int pageIndex = localX + localY * pagePerLayer;
                            var p = pages[pageIndex];
                            int newLocalY = pagePerLayer - offsetY + y;
                            p.gy = layerMinY + newLocalY;
                            AddDirtyPage(p);
                        }
                    }
                }
                else
                {
                    // 向下移动：上方废弃的 page 镜像到下方新位置
                    for (int y = pagePerLayer + offsetY; y < pagePerLayer; y++)
                    {
                        for (int x = 0; x < pagePerLayer; x++)
                        {
                            int localX = (x + layer.rectOffset.x) % pagePerLayer;
                            int localY = (y + layer.rectOffset.y) % pagePerLayer;
                            if (localX < 0) localX += pagePerLayer;
                            if (localY < 0) localY += pagePerLayer;

                            int pageIndex = localX + localY * pagePerLayer;
                            var p = pages[pageIndex];
                            int newLocalY = y - (pagePerLayer + offsetY);
                            p.gy = layerMinY + newLocalY;
                            AddDirtyPage(p);
                        }
                    }
                }

                // 更新环形缓冲区偏移
                if (!_isInit)
                {
                    layer.rectOffset.x = 0;
                    layer.rectOffset.y = 0;
                }
                else
                {
                    layer.rectOffset.x += offsetX;
                    layer.rectOffset.y += offsetY;
                }

                // 保证 rectOffset 为正数（取模运算）
                if (layer.rectOffset.x < 0)
                    layer.rectOffset.x = layer.rectOffset.x % pagePerLayer + pagePerLayer;
                if (layer.rectOffset.y < 0)
                    layer.rectOffset.y = layer.rectOffset.y % pagePerLayer + pagePerLayer;

                // 记录当前帧的窗口范围
                layer.prevRectXY = new RectInt(layerMinX, layerMinY, layerMaxX, layerMaxY);

                // 计算该层的像素空间矩形（传给 Shader 用于 mip 选择）
                float pageMinPX = layerMinX * layer.pixelSize;
                float pageMinPY = layerMinY * layer.pixelSize;
                float pageMaxPX = (layerMaxX + 1) * layer.pixelSize;
                float pageMaxPY = (layerMaxY + 1) * layer.pixelSize;
                _clipmapLayerRectArray[i] = new Vector4(pageMinPX, pageMinPY, pageMaxPX, pageMaxPY);

                // 计算该层的 UV 变换参数
                // 从虚拟纹理像素坐标 → 间接表 UV 的变换：
                //   indirectUV.x = pixelCoord.x * clipXS + clipTX
                //   indirectUV.y = pixelCoord.y * clipXS + clipTY（注意 Y 方向同理）
                float clipXS = 1f / (layer.pixelSize * pagePerLayer);
                float clipYS = 1f / (layer.pixelSize * pagePerLayer);
                float clipTX = -layerMinX / (float)pagePerLayer;
                float clipTY = -layerMinY / (float)pagePerLayer;
                _clipmapLayerUVSTArray[i] = new Vector4(clipXS, clipYS, clipTX, clipTY);

                if (!anyLayerUpdate)
                    anyLayerUpdate = true;
            }
        }

        // 更新全局 Shader 数组
        if (anyLayerUpdate)
        {
            Shader.SetGlobalVectorArray(_CLIPMAP_LAYER_RECT_ARRAY, _clipmapLayerRectArray);
            Shader.SetGlobalVectorArray(_CLIPMAP_LAYER_UVST_ARRAY, _clipmapLayerUVSTArray);
        }

        if (!_isInit)
            _isInit = true;

        // 重置强制更新标记
        if (forceUpdate)
            forceUpdate = false;
    }

    /// <summary>
    /// 将 page 加入脏页队列（避免重复添加）。
    /// 如果该 Page 之前已有物理 Tile，先回收到空闲栈，
    /// 这样滚出窗口的 Tile 可以直接被滚入窗口的 Page 复用。
    /// </summary>
    private void AddDirtyPage(ClipmapVTPage page)
    {
        if (page.loadFlag == ClipmapVTPage.FLAG_LOADING)
            return; // 已在队列中

        // 回收旧的物理 Tile（如果有的话）
        if (page.physTile != null)
        {
            // 先清除间接表中的旧映射
            ClearOldPageMapping(page);
            // 回收物理 Tile 到空闲栈
            _physical.RecycleTile(page.physTile);
        }

        page.loadFlag = ClipmapVTPage.FLAG_LOADING;
        _dirtyPages.Add(page);
    }

    // ==================== 第二步：分配物理 Tile ====================

    /// <summary>
    /// 为脏页分配物理 Tile，限制单帧最大处理数量。
    /// 优先从物理纹理缓存字典中查找已有内容的 Tile 进行复用，
    /// 命中缓存时跳过渲染，仅重新绑定 page ↔ Tile 引用。
    /// 缓存未命中时，从空闲栈中取 Tile（滚出窗口的 Page 已在收集阶段回收了 Tile）。
    /// </summary>
    private void AllocateDirtyPages()
    {
        // 清空按 slice 分组的列表
        for (int i = 0; i < _physicalUpdateList.Length; i++)
            _physicalUpdateList[i].Clear();

        int renderCount = 0;
        int processedCount = 0;

        for (int i = 0; i < _dirtyPages.Count; i++)
        {
            if (renderCount >= maxRenderPagesPerFrame)
                break;

            var page = _dirtyPages[i];

            // 优先尝试从缓存字典中复用已有的物理 Tile
            // 如果物理纹理中已有 (mip, gx, gy) 对应的渲染结果，直接复用，跳过渲染
            if (_physical.TryReuseTile(page))
            {
                // 缓存命中：Tile 已重新绑定到 page，无需渲染
                // 但仍需更新间接表映射（在 UpdateIndirectionTexture 中处理）
                processedCount++;
                continue;
            }

            // 缓存未命中：从空闲栈分配物理 Tile
            // 滚出窗口的 Page 已在 AddDirtyPage 中回收了 Tile，空闲栈中有可用 Tile
            if (!_physical.AllocTile(page))
            {
                // 空闲栈为空，跳过（理论上不应发生，因为回收和分配是对等的）
                break;
            }

            // 按 slice 分组，后续渲染时按 slice 设置 RenderTarget
            _physicalUpdateList[page.physTile.depth].Add(page);

            renderCount++;
            processedCount++;
        }

        // 从脏页队列中移除已处理的 page
        if (processedCount > 0)
        {
            _dirtyPages.RemoveRange(0, processedCount);
        }
    }

    /// <summary>
    /// 清除被淘汰的旧 Page 在间接表中的映射。
    /// </summary>
    private void ClearOldPageMapping(ClipmapVTPage oldPage)
    {
        oldPage.loadFlag = ClipmapVTPage.FLAG_NONE;

        // 找到旧 page 所在的 layer
        if (oldPage.mipLevel >= 0 && oldPage.mipLevel < mipCount)
        {
            var layer = _layers[oldPage.mipLevel];
            // 遍历该层的 page 数组，找到匹配的 page 并清除间接表映射
            for (int j = 0; j < layer.pages.Length; j++)
            {
                if (layer.pages[j] == oldPage)
                {
                    int localX = j % pagePerLayer;
                    int localY = j / pagePerLayer;
                    _indirection.ClearPageMapping(oldPage.mipLevel, localX, localY);
                    break;
                }
            }
        }
    }

    // ==================== 第三步：渲染脏页内容 ====================

    /// <summary>
    /// 将脏页的纹理内容渲染到物理纹理中。
    ///
    /// 使用 DrawMeshInstanced 批量绘制：
    /// - 每个 Page 对应一个全屏面片实例
    /// - 通过实例化数据传递 UV 变换参数
    /// - 渲染目标为物理纹理的对应 slice
    /// </summary>
    private void RenderDirtyPages()
    {
        if (renderPageMaterial == null) return;

        bool hasAnyPage = false;
        for (int i = 0; i < _physicalUpdateList.Length; i++)
        {
            if (_physicalUpdateList[i].Count > 0)
            {
                hasAnyPage = true;
                break;
            }
        }
        if (!hasAnyPage) return;

        int renderCount = 0;

        // 获取 border padding 参数
        _physical.GetPaddingParams(pagePixelSize, out float scalePadding, out float offsetPadding);

        // border 在虚拟纹理 UV 中的偏移比例（相对于单个 Page 的 UV 大小）
        // borderUVRatio = border / pagePixelSize
        float borderUVRatio = (float)borderPadding / pagePixelSize;

        // 物理纹理中单个 Tile 的归一化尺寸
        float pScaleX = (float)_physical.tilePixelSize / _physical.realWidth;
        float pScaleY = (float)_physical.tilePixelSize / _physical.realHeight;

        _cmd.Clear();
        _cmd.BeginSample("ClipmapVT_RenderPages");
        _cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);

        var rt = _physical.rts[0]; // 基色纹理

        // 按 slice 遍历
        for (int sliceIdx = 0; sliceIdx < _physicalUpdateList.Length; sliceIdx++)
        {
            var list = _physicalUpdateList[sliceIdx];
            if (list.Count == 0) continue;

            // 设置渲染目标为物理纹理的指定 slice
            RenderTargetIdentifier rtId = new RenderTargetIdentifier(
                rt, 0, CubemapFace.Unknown, sliceIdx);
            _cmd.SetRenderTarget(rtId, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);

            for (int i = 0; i < list.Count; i++)
            {
                var page = list[i];

                // 跳过 physTile 已被淘汰的 Page（可能在本帧分配过程中被后续 AllocTile 淘汰）
                if (page.physTile == null) continue;

                // 计算该 Page 在虚拟纹理中的 UV 范围
                // 虚拟纹理 UV = page全局坐标 * pixelSize / virtualTextureSize
                float vPageUVSizeX = (float)_layers[page.mipLevel].pixelSize / _virtualTextureSize;
                float vPageUVSizeY = vPageUVSizeX;
                float vPageUVX = page.gx * vPageUVSizeX;
                float vPageUVY = page.gy * vPageUVSizeY;

                // 带 border padding 的 UV 变换
                // scalePadding = tilePixelSize / pagePixelSize，将 Page UV 范围扩大到包含 border
                float vScaleX = vPageUVSizeX * scalePadding;
                float vScaleY = vPageUVSizeY * scalePadding;
                // borderUVRatio = border / pagePixelSize，border 对应的虚拟纹理 UV 偏移
                float vPosX = vPageUVX - borderUVRatio * vPageUVSizeX;
                float vPosY = vPageUVY - borderUVRatio * vPageUVSizeY;

                _renderPageData[renderCount] = new Vector4(vScaleX, vScaleY, vPosX, vPosY);

                // 计算物理 Tile 在物理纹理中的 NDC 坐标
                // 通过自定义 instanced property 传递，不使用 TRS 矩阵，
                // 因为 URP 的 Camera Relative Rendering 会污染 UNITY_MATRIX_M
                float pPosX = page.physTile.rect.x / _physical.realWidth + pScaleX * 0.5f;
                float pPosY = page.physTile.rect.y / _physical.realHeight + pScaleY * 0.5f;
                pPosX = pPosX * 2f - 1f; // [0,1] → [-1,1]
                pPosY = pPosY * 2f - 1f;

                // xy: NDC 缩放, zw: NDC 平移
                _renderPageTileData[renderCount] = new Vector4(pScaleX, pScaleY, pPosX, pPosY);

                // 渲染内容已准备好，标记为已加载
                page.loadFlag = ClipmapVTPage.FLAG_LOADED;

                renderCount++;

                // 达到批次上限或最后一个 Page 时，提交绘制
                bool isLast = (i == list.Count - 1);
                if ((renderCount == MAX_RENDER_BATCH || isLast) && renderCount > 0)
                {
                    var block = new MaterialPropertyBlock();
                    block.SetVectorArray(_VirtualTextureUVTransform, _renderPageData);
                    block.SetVectorArray(_PhysicalTileTransform, _renderPageTileData);
                    _cmd.DrawMeshInstanced(
                        GetFullscreenQuad(),
                        0,
                        renderPageMaterial,
                        0,
                        _renderPageTRS,
                        renderCount,
                        block);
                    renderCount = 0;
                }
            }
        }

        _cmd.EndSample("ClipmapVT_RenderPages");
        Graphics.ExecuteCommandBuffer(_cmd);
        _cmd.Clear();
    }

    // ==================== 第四步：更新间接表 ====================

    /// <summary>
    /// 更新间接表映射。
    /// 遍历所有 Layer 中已加载的 Page，将其物理 Tile 信息写入间接表。
    /// </summary>
    private void UpdateIndirectionTexture()
    {
        bool anyUpdate = false;

        for (int layerIdx = 0; layerIdx < _layers.Length; layerIdx++)
        {
            var layer = _layers[layerIdx];
            bool layerDirty = false;

            for (int i = 0; i < layer.pages.Length; i++)
            {
                var page = layer.pages[i];

                if (page.loadFlag == ClipmapVTPage.FLAG_LOADED && page.physTile != null)
                {
                    _physical.GetTileIndex(page.physTile, out int tileX, out int tileY);

                    int localX = i % pagePerLayer;
                    int localY = i / pagePerLayer;

                    _indirection.SetPageMapping(
                        layerIdx, localX, localY,
                        tileX, tileY,
                        page.mipLevel,
                        page.physTile.depth);

                    layerDirty = true;
                }
            }

            if (layerDirty)
                anyUpdate = true;
        }

        if (anyUpdate)
        {
            _indirection.ApplyDirtyLayers();
        }
    }

    // ==================== 第五步：更新 Shader 参数 ====================

    /// <summary>
    /// 设置全局 Shader 参数，供地形 Shader 采样虚拟纹理使用。
    /// </summary>
    private void UpdateShaderParams()
    {
        if (_indirection == null || _physical == null) return;

        // 间接表纹理
        Shader.SetGlobalTexture(_VT_INDIRECT_TEX, _indirection.texture);

        // 物理纹理（基色）
        Shader.SetGlobalTexture(_VT_PHYSICAL_TEX, _physical.rts[0]);

        // 虚拟纹理参数
        // x: pagePerLayer（间接表分辨率）
        // y: virtualTextureSize（虚拟纹理总像素）
        // z: mipCount - 1（最大 mip level）
        // w: pagePixelSize
        Shader.SetGlobalVector(_VT_PARAM, new Vector4(
            pagePerLayer,
            _virtualTextureSize,
            mipCount - 1,
            pagePixelSize));

        // 物理纹理参数
        // x: tilePixelSize（含 border 的 Tile 像素大小）
        // y: 1.0 / realWidth（物理纹理归一化系数）
        // z: tileCountX
        // w: tileCountY
        Shader.SetGlobalVector(_VT_PHYS_TEX_PARAM, new Vector4(
            _physical.tilePixelSize,
            1f / _physical.realWidth,
            _physical.tileCountX,
            _physical.tileCountY));

        // Padding 参数
        // x, y: UV 缩放系数（采样时缩小 UV 避开 border）
        // z, w: UV 偏移系数
        _physical.GetPaddingParams(pagePixelSize, out float scalePadding, out float offsetPadding);
        float innerScale = 1f / scalePadding; // 采样时的缩小系数
        Shader.SetGlobalVector(_VT_PADDING_PARAM, new Vector4(
            innerScale,
            innerScale,
            offsetPadding,
            offsetPadding));

        // 调试可视化参数
        UpdateDebugShaderParams();
    }

    // ==================== 工具方法 ====================

    /// <summary>
    /// 获取全屏四边形 Mesh（用于实例化绘制）。
    /// </summary>
    private Mesh _fullscreenQuad;
    private Mesh GetFullscreenQuad()
    {
        if (_fullscreenQuad == null)
        {
            _fullscreenQuad = new Mesh();
            _fullscreenQuad.name = "ClipmapVT_FullscreenQuad";
            _fullscreenQuad.vertices = new Vector3[]
            {
                new Vector3(-1f, -1f, 0f),
                new Vector3(-1f,  1f, 0f),
                new Vector3( 1f,  1f, 0f),
                new Vector3( 1f, -1f, 0f)
            };
            _fullscreenQuad.uv = new Vector2[]
            {
                new Vector2(0f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
                new Vector2(1f, 0f)
            };
            _fullscreenQuad.triangles = new int[] { 0, 1, 2, 0, 2, 3 };
            _fullscreenQuad.UploadMeshData(true);
        }
        return _fullscreenQuad;
    }

    /// <summary>
    /// 自动创建默认的 renderPageMaterial。
    /// 查找 "Hidden/VT/RenderPage" Shader 并创建材质。
    /// </summary>
    private void CreateDefaultRenderPageMaterial()
    {
        Shader renderPageShader = Shader.Find("Hidden/VT/RenderPage");
        if (renderPageShader == null)
        {
            Debug.LogError("[ClipmapVirtualTexture] 找不到 Shader 'Hidden/VT/RenderPage'，请确保 VTRenderPage.shader 已添加到项目中。");
            return;
        }

        renderPageMaterial = new Material(renderPageShader);
        renderPageMaterial.name = "VT_RenderPage_Auto";
        renderPageMaterial.hideFlags = HideFlags.HideAndDontSave;
        renderPageMaterial.enableInstancing = true;
        _autoCreatedMaterial = true;

        // 如果有高度图，传递给材质
        if (heightMap != null)
        {
            renderPageMaterial.SetTexture("_HeightMap", heightMap);
            renderPageMaterial.SetFloat("_HasHeightMap", 1.0f);
        }
        else
        {
            renderPageMaterial.SetFloat("_HasHeightMap", 0.0f);
        }

        Debug.Log("[ClipmapVirtualTexture] 已自动创建 renderPageMaterial");
    }

    /// <summary>
    /// 释放所有资源。
    /// </summary>
    private void Release()
    {
        _indirection?.Release();
        _physical?.Release();

        if (_cmd != null)
        {
            _cmd.Release();
            _cmd = null;
        }

        // 销毁自动创建的材质
        if (_autoCreatedMaterial && renderPageMaterial != null)
        {
            if (Application.isPlaying)
                Destroy(renderPageMaterial);
            else
                DestroyImmediate(renderPageMaterial);
            renderPageMaterial = null;
            _autoCreatedMaterial = false;
        }

        // 恢复 Terrain 原始材质并销毁可视化材质
        if (_isPageOverlayActive && terrain != null && _originalTerrainMaterial != null)
        {
            terrain.materialTemplate = _originalTerrainMaterial;
            _isPageOverlayActive = false;
        }
        _originalTerrainMaterial = null;

        if (_pageVisualizeMaterial != null)
        {
            if (Application.isPlaying)
                Destroy(_pageVisualizeMaterial);
            else
                DestroyImmediate(_pageVisualizeMaterial);
            _pageVisualizeMaterial = null;
        }

        if (_fullscreenQuad != null)
        {
            if (Application.isPlaying)
                Destroy(_fullscreenQuad);
            else
                DestroyImmediate(_fullscreenQuad);
            _fullscreenQuad = null;
        }

        _layers = null;
        _dirtyPages.Clear();
        _isInit = false;

        Debug.Log("[ClipmapVirtualTexture] 资源已释放");
    }

    // ==================== 调试接口 ====================

    /// <summary>
    /// 获取当前脏页队列中的 Page 数量。
    /// </summary>
    public int GetPendingDirtyPageCount()
    {
        return _dirtyPages.Count;
    }

    /// <summary>
    /// 获取物理纹理的总 Tile 数量。
    /// </summary>
    public int GetTotalTileCount()
    {
        return _physical != null ? _physical.totalTileCount : 0;
    }

    /// <summary>
    /// 获取指定 Layer 的信息（调试用）。
    /// </summary>
    public ClipmapVTLayer GetLayer(int index)
    {
        if (_layers != null && index >= 0 && index < _layers.Length)
            return _layers[index];
        return null;
    }

    /// <summary>
    /// 强制刷新所有 Page。
    /// </summary>
    public void ForceRefresh()
    {
        forceUpdate = true;
    }

    /// <summary>
    /// 强制重新初始化整个虚拟纹理系统。
    /// 释放所有资源后重新创建，等同于 OnDisable + OnEnable。
    /// </summary>
    public void ForceInitialize()
    {
        Release();
        Initialize();
        Debug.Log("[ClipmapVirtualTexture] 已强制重新初始化");
    }

    // ==================== Page 可视化 ====================

    /// <summary>
    /// 每个 Mip Level 对应的可视化颜色。
    /// </summary>
    private static readonly Color[] MIP_COLORS = new Color[]
    {
        new Color(1.0f, 0.0f, 0.0f, 0.6f),   // Mip 0 - 红
        new Color(0.0f, 1.0f, 0.0f, 0.6f),   // Mip 1 - 绿
        new Color(0.0f, 0.5f, 1.0f, 0.6f),   // Mip 2 - 蓝
        new Color(1.0f, 1.0f, 0.0f, 0.6f),   // Mip 3 - 黄
        new Color(1.0f, 0.5f, 0.0f, 0.6f),   // Mip 4 - 橙
        new Color(1.0f, 0.0f, 1.0f, 0.6f),   // Mip 5 - 品红
        new Color(0.0f, 1.0f, 1.0f, 0.6f),   // Mip 6 - 青
        new Color(0.5f, 0.0f, 0.5f, 0.6f),   // Mip 7 - 紫
        new Color(0.5f, 0.5f, 0.5f, 0.6f),   // Mip 8 - 灰
    };

    private static readonly int _VT_MIP_COUNT = Shader.PropertyToID("_VTMipCount");
    private static readonly int _VT_PAGE_PER_LAYER = Shader.PropertyToID("_VTPagePerLayer");
    private static readonly int _VT_VIRTUAL_SIZE = Shader.PropertyToID("_VTVirtualSize");
    private static readonly int _VT_TERRAIN_SIZE = Shader.PropertyToID("_VTTerrainSize");
    private static readonly int _VT_TERRAIN_MIN = Shader.PropertyToID("_VTTerrainMin");

    /// <summary>
    /// 更新 Shader 端的 Page 可视化参数。
    /// 当 showPageOverlay 开启时，替换 Terrain 材质为可视化 Shader；
    /// 关闭时恢复原始材质。
    /// </summary>
    private void UpdateDebugShaderParams()
    {
        // 始终更新全局参数（可视化 Shader 需要这些数据）
        Shader.SetGlobalFloat(_VT_MIP_COUNT, mipCount);
        Shader.SetGlobalFloat(_VT_PAGE_PER_LAYER, pagePerLayer);
        Shader.SetGlobalFloat(_VT_VIRTUAL_SIZE, _virtualTextureSize);
        Shader.SetGlobalFloat(_VT_TERRAIN_SIZE, (float)terrainSize);

        if (terrain == null) return;

        // 设置地形最小点（世界坐标），供 Shader 计算 terrainUV
        Vector3 tMin = terrain.transform.position;
        Shader.SetGlobalVector(_VT_TERRAIN_MIN, new Vector4(tMin.x, tMin.y, tMin.z, 0));

        // 开启可视化
        if (showPageOverlay && !_isPageOverlayActive)
        {
            // 保存原始材质
            if (_originalTerrainMaterial == null)
            {
                _originalTerrainMaterial = terrain.materialTemplate;
            }

            // 创建可视化材质（懒加载）
            if (_pageVisualizeMaterial == null)
            {
                Shader vizShader = Shader.Find("Clipmap/VT/PageVisualize");
                if (vizShader == null)
                {
                    Debug.LogError("[ClipmapVirtualTexture] 找不到 Shader 'Hidden/VT/PageVisualize'");
                    return;
                }
                _pageVisualizeMaterial = new Material(vizShader);
                _pageVisualizeMaterial.name = "VT_PageVisualize_Auto";
                _pageVisualizeMaterial.hideFlags = HideFlags.HideAndDontSave;
            }

            // 替换 Terrain 材质
            terrain.materialTemplate = _pageVisualizeMaterial;
            _isPageOverlayActive = true;

            Debug.Log("[ClipmapVirtualTexture] Page 可视化已开启");
        }
        // 关闭可视化
        else if (!showPageOverlay && _isPageOverlayActive)
        {
            // 恢复原始材质
            if (_originalTerrainMaterial != null)
            {
                terrain.materialTemplate = _originalTerrainMaterial;
            }
            _isPageOverlayActive = false;

            Debug.Log("[ClipmapVirtualTexture] Page 可视化已关闭");
        }
    }

#if UNITY_EDITOR
    /// <summary>
    /// 在 Scene 视图中绘制所有 Page 的线框矩形。
    /// 不同 Mip Level 使用不同颜色，方便直观观察 Clipmap 的分页情况。
    /// </summary>
    private void OnDrawGizmos()
    {
        if (!showPageGizmos || _layers == null || terrain == null) return;

        Vector3 terrainMin = terrain.transform.position;
        float terrainSizeF = (float)terrainSize;

        for (int layerIdx = 0; layerIdx < _layers.Length; layerIdx++)
        {
            var layer = _layers[layerIdx];
            Color color = MIP_COLORS[layerIdx % MIP_COLORS.Length];

            // 线框颜色（不透明）
            Color wireColor = color;
            wireColor.a = 1.0f;

            // 填充颜色（半透明）
            Color fillColor = color;
            fillColor.a = 0.08f;

            // 计算该层每个 Page 覆盖的世界空间大小
            float pageWorldSize = (float)layer.pixelSize / _virtualTextureSize * terrainSizeF;

            var prevRect = layer.prevRectXY;

            for (int i = 0; i < layer.pages.Length; i++)
            {
                var page = layer.pages[i];

                // 使用 page 的全局坐标计算世界位置
                float worldX = page.gx * pageWorldSize + terrainMin.x;
                float worldZ = page.gy * pageWorldSize + terrainMin.z;

                // 只绘制在地形范围内的 Page
                if (worldX + pageWorldSize < terrainMin.x || worldX > terrainMin.x + terrainSizeF) continue;
                if (worldZ + pageWorldSize < terrainMin.z || worldZ > terrainMin.z + terrainSizeF) continue;

                Vector3 center = new Vector3(
                    worldX + pageWorldSize * 0.5f,
                    terrainMin.y + gizmoHeightOffset + layerIdx * 0.5f, // 每层略微抬高，避免重叠
                    worldZ + pageWorldSize * 0.5f);
                Vector3 size = new Vector3(pageWorldSize, 0.01f, pageWorldSize);

                // 绘制半透明填充
                Gizmos.color = fillColor;
                Gizmos.DrawCube(center, size);

                // 绘制线框
                Gizmos.color = wireColor;
                Gizmos.DrawWireCube(center, size);
            }
        }
    }
#endif
}
