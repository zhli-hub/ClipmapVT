using UnityEngine;
using UnityEngine.Experimental.Rendering;

/// <summary>
/// 虚拟纹理间接表（Indirection Texture）管理器。
///
/// Clipmap 方案下，Indirection Texture 使用 Texture2DArray 格式（不使用 Mipmap），
/// 每个 Clipmap Layer 对应一个 slice，每个 slice 的分辨率 = pagePerLayer × pagePerLayer。
///
/// 每个纹素存储该 Page 在物理纹理中的映射信息：
///   R: Physical Tile X 索引
///   G: Physical Tile Y 索引
///   B: Mip Level
///   A: TextureArray slice 索引（物理纹理的 depth）
///
/// 使用 Texture2D + SetPixels + Apply 方式上传 GPU，
/// 只更新有脏页的层，避免每帧全量上传。
/// </summary>
public class VTIndirectionTexture
{
    /// <summary>每层每边的 page 数量（= Indirection Texture 每个 slice 的分辨率）</summary>
    public int pagePerLayer { get; private set; }

    /// <summary>总层数（= TextureArray 的 slice 数量）</summary>
    public int layerCount { get; private set; }

    /// <summary>Indirection Texture（Texture2DArray 格式）</summary>
    public Texture2DArray texture { get; private set; }

    /// <summary>每层的脏标记，为 true 时需要重新上传该层数据到 GPU</summary>
    private bool[] _layerDirty;

    /// <summary>每层的像素数据缓存（CPU 端），用于批量上传</summary>
    private Color32[][] _layerPixels;

    /// <summary>
    /// 构造间接表管理器。
    /// </summary>
    /// <param name="pagePerLayer">每层每边的 page 数量</param>
    /// <param name="layerCount">总层数（mip level 数量）</param>
    public VTIndirectionTexture(int pagePerLayer, int layerCount)
    {
        this.pagePerLayer = pagePerLayer;
        this.layerCount = layerCount;

        // 创建 Texture2DArray
        texture = new Texture2DArray(
            pagePerLayer,
            pagePerLayer,
            layerCount,
            TextureFormat.RGBA32,
            false); // 不使用 mipmap

        texture.filterMode = FilterMode.Point; // 间接表必须使用点采样
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.name = "VTIndirectionTex";

        // 初始化像素缓存和脏标记
        int pixelCount = pagePerLayer * pagePerLayer;
        _layerPixels = new Color32[layerCount][];
        _layerDirty = new bool[layerCount];

        for (int i = 0; i < layerCount; i++)
        {
            _layerPixels[i] = new Color32[pixelCount];
            _layerDirty[i] = false;

            // 初始化为全黑（无效映射）
            for (int j = 0; j < pixelCount; j++)
            {
                _layerPixels[i][j] = new Color32(0, 0, 0, 0);
            }
        }

        // 上传初始数据
        for (int i = 0; i < layerCount; i++)
        {
            texture.SetPixelData(_layerPixels[i], 0, i);
        }
        texture.Apply(false);

        Debug.Log($"[VTIndirectionTexture] 初始化完成: " +
                  $"分辨率 {pagePerLayer}x{pagePerLayer}, " +
                  $"层数 {layerCount}");
    }

    /// <summary>
    /// 更新单个 Page 在间接表中的映射信息。
    ///
    /// 将 Page 的物理 Tile 位置写入对应层的对应纹素。
    /// localX/localY 是该 Page 在 Layer 内的局部坐标（经过环形寻址后的坐标）。
    /// </summary>
    /// <param name="layerIndex">层索引（= mip level）</param>
    /// <param name="localX">Layer 内局部 X 坐标 [0, pagePerLayer)</param>
    /// <param name="localY">Layer 内局部 Y 坐标 [0, pagePerLayer)</param>
    /// <param name="physTileX">物理 Tile X 索引</param>
    /// <param name="physTileY">物理 Tile Y 索引</param>
    /// <param name="mipLevel">该 Page 的 mip level</param>
    /// <param name="physDepth">物理纹理 TextureArray slice 索引</param>
    public void SetPageMapping(int layerIndex, int localX, int localY,
                                int physTileX, int physTileY, int mipLevel, int physDepth)
    {
        if (layerIndex < 0 || layerIndex >= layerCount) return;
        if (localX < 0 || localX >= pagePerLayer || localY < 0 || localY >= pagePerLayer) return;

        int pixelIndex = localX + localY * pagePerLayer;
        _layerPixels[layerIndex][pixelIndex] = new Color32(
            (byte)physTileX,
            (byte)physTileY,
            (byte)mipLevel,
            (byte)physDepth);

        _layerDirty[layerIndex] = true;
    }

    /// <summary>
    /// 清除单个 Page 在间接表中的映射（设为无效）。
    /// </summary>
    /// <param name="layerIndex">层索引</param>
    /// <param name="localX">Layer 内局部 X 坐标</param>
    /// <param name="localY">Layer 内局部 Y 坐标</param>
    public void ClearPageMapping(int layerIndex, int localX, int localY)
    {
        if (layerIndex < 0 || layerIndex >= layerCount) return;
        if (localX < 0 || localX >= pagePerLayer || localY < 0 || localY >= pagePerLayer) return;

        int pixelIndex = localX + localY * pagePerLayer;
        _layerPixels[layerIndex][pixelIndex] = new Color32(0, 0, 0, 0);
        _layerDirty[layerIndex] = true;
    }

    /// <summary>
    /// 标记指定层为脏（需要重新上传到 GPU）。
    /// </summary>
    public void MarkLayerDirty(int layerIndex)
    {
        if (layerIndex >= 0 && layerIndex < layerCount)
            _layerDirty[layerIndex] = true;
    }

    /// <summary>
    /// 标记所有层为脏。
    /// </summary>
    public void MarkAllDirty()
    {
        for (int i = 0; i < layerCount; i++)
            _layerDirty[i] = true;
    }

    /// <summary>
    /// 将所有脏层的像素数据上传到 GPU。
    /// 只上传标记为脏的层，避免不必要的数据传输。
    /// </summary>
    /// <returns>实际上传的层数</returns>
    public int ApplyDirtyLayers()
    {
        int uploadCount = 0;
        bool anyDirty = false;

        for (int i = 0; i < layerCount; i++)
        {
            if (_layerDirty[i])
            {
                texture.SetPixelData(_layerPixels[i], 0, i);
                _layerDirty[i] = false;
                uploadCount++;
                anyDirty = true;
            }
        }

        if (anyDirty)
        {
            texture.Apply(false);
        }

        return uploadCount;
    }

    /// <summary>
    /// 强制上传所有层的数据到 GPU（忽略脏标记）。
    /// </summary>
    public void ForceApplyAll()
    {
        for (int i = 0; i < layerCount; i++)
        {
            texture.SetPixelData(_layerPixels[i], 0, i);
            _layerDirty[i] = false;
        }
        texture.Apply(false);
    }

    /// <summary>
    /// 根据 ClipmapVTLayer 的数据批量更新指定层的间接表。
    /// 遍历该层所有 Page，将已加载的 Page 的物理 Tile 信息写入间接表。
    /// </summary>
    /// <param name="layer">Clipmap VT Layer</param>
    /// <param name="physicalTexture">物理纹理管理器（用于获取 Tile 索引）</param>
    public void UpdateFromLayer(ClipmapVTLayer layer, VTPhysicalTexture physicalTexture)
    {
        int layerIdx = layer.mipLevel;
        if (layerIdx < 0 || layerIdx >= layerCount) return;

        int totalPages = pagePerLayer * pagePerLayer;
        for (int i = 0; i < totalPages; i++)
        {
            var page = layer.pages[i];
            if (page.loadFlag == ClipmapVTPage.FLAG_LOADED && page.physTile != null)
            {
                // 获取物理 Tile 的索引坐标
                physicalTexture.GetTileIndex(page.physTile, out int tileX, out int tileY);

                // 计算该 page 在 Layer 内的局部坐标
                int localX = i % pagePerLayer;
                int localY = i / pagePerLayer;

                _layerPixels[layerIdx][i] = new Color32(
                    (byte)tileX,
                    (byte)tileY,
                    (byte)page.mipLevel,
                    (byte)page.physTile.depth);
            }
            else
            {
                _layerPixels[layerIdx][i] = new Color32(0, 0, 0, 0);
            }
        }

        _layerDirty[layerIdx] = true;
    }

    /// <summary>
    /// 获取指定层指定位置的当前映射数据（调试用）。
    /// </summary>
    public Color32 GetPageMappingData(int layerIndex, int localX, int localY)
    {
        if (layerIndex < 0 || layerIndex >= layerCount) return new Color32(0, 0, 0, 0);
        if (localX < 0 || localX >= pagePerLayer || localY < 0 || localY >= pagePerLayer)
            return new Color32(0, 0, 0, 0);

        return _layerPixels[layerIndex][localX + localY * pagePerLayer];
    }

    /// <summary>
    /// 释放 GPU 资源。
    /// </summary>
    public void Release()
    {
        if (texture != null)
        {
            if (Application.isPlaying)
                Object.Destroy(texture);
            else
                Object.DestroyImmediate(texture);
            texture = null;
        }
    }
}
