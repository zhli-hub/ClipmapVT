using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;

/// <summary>
/// ClipmapVirtualTexture 自定义 Inspector。
/// 在运行时可视化物理纹理（每个 slice）和间接表纹理（每层）的内容。
/// </summary>
[CustomEditor(typeof(ClipmapVirtualTexture))]
public class ClipmapVirtualTextureEditor : Editor
{
    // ==================== 折叠状态 ====================
    private bool _foldoutPhysical = true;
    private bool _foldoutIndirection = true;
    private bool _foldoutStats = true;

    // ==================== 物理纹理预览 ====================
    private int _physicalSliceIndex = 0;
    private int _physicalPreviewSize = 256;
    private RenderTexture _physicalPreviewRT;
    private Material _sliceBlitMaterial;

    // ==================== 间接表预览 ====================
    private int _indirectionLayerIndex = 0;
    private int _indirectionPreviewSize = 256;
    private RenderTexture _indirectionPreviewRT;
    private Material _indirectionSliceBlitMaterial;

    // ==================== 生命周期 ====================

    private void OnDisable()
    {
        CleanupPreviewResources();
    }

    private void OnDestroy()
    {
        CleanupPreviewResources();
    }

    private void CleanupPreviewResources()
    {
        SafeDestroyRT(ref _physicalPreviewRT);
        SafeDestroyRT(ref _indirectionPreviewRT);

        if (_sliceBlitMaterial != null)
        {
            DestroyImmediate(_sliceBlitMaterial);
            _sliceBlitMaterial = null;
        }

        if (_indirectionSliceBlitMaterial != null)
        {
            DestroyImmediate(_indirectionSliceBlitMaterial);
            _indirectionSliceBlitMaterial = null;
        }
    }

    private void SafeDestroyRT(ref RenderTexture rt)
    {
        if (rt != null)
        {
            rt.Release();
            DestroyImmediate(rt);
            rt = null;
        }
    }

    // ==================== Inspector 绘制 ====================

    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();

        var vt = (ClipmapVirtualTexture)target;

        EditorGUILayout.Space(10);
        EditorGUILayout.LabelField("虚拟纹理调试面板", EditorStyles.boldLabel);

        if (!Application.isPlaying)
        {
            EditorGUILayout.HelpBox("请在 Play 模式下查看物理纹理和间接表的可视化预览。", MessageType.Info);
            return;
        }

        // 操作按钮
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("强制初始化", GUILayout.Height(28)))
        {
            vt.ForceInitialize();
        }
        if (GUILayout.Button("强制刷新所有页", GUILayout.Height(28)))
        {
            vt.ForceRefresh();
        }
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(5);

        try
        {
            DrawStatsSection(vt);
            EditorGUILayout.Space(5);
            DrawPhysicalTextureSection(vt);
            EditorGUILayout.Space(5);
            DrawIndirectionTextureSection(vt);
        }
        catch (System.Exception e)
        {
            EditorGUILayout.HelpBox($"可视化预览出错: {e.Message}", MessageType.Error);
            Debug.LogException(e);
        }

        // 运行时持续刷新
        if (Application.isPlaying)
        {
            Repaint();
        }
    }

    // ==================== 统计信息 ====================

    private void DrawStatsSection(ClipmapVirtualTexture vt)
    {
        _foldoutStats = EditorGUILayout.Foldout(_foldoutStats, "运行时统计", true, EditorStyles.foldoutHeader);
        if (!_foldoutStats) return;

        EditorGUI.indentLevel++;

        int pendingPages = vt.GetPendingDirtyPageCount();
        int totalTiles = vt.GetTotalTileCount();

        EditorGUILayout.LabelField("待处理脏页数", pendingPages.ToString());
        EditorGUILayout.LabelField("物理 Tile 总数", totalTiles.ToString());

        for (int i = 0; i < vt.mipCount; i++)
        {
            var layer = vt.GetLayer(i);
            if (layer != null)
            {
                int loadedCount = 0;
                for (int j = 0; j < layer.pages.Length; j++)
                {
                    if (layer.pages[j].loadFlag == ClipmapVTPage.FLAG_LOADED)
                        loadedCount++;
                }
                EditorGUILayout.LabelField(
                    $"  Layer {i} (Mip {i})",
                    $"已加载 {loadedCount}/{layer.pages.Length} 页, " +
                    $"窗口 ({layer.prevRectXY.x},{layer.prevRectXY.y})");
            }
        }

        EditorGUI.indentLevel--;
    }

    // ==================== 物理纹理预览 ====================

    private void DrawPhysicalTextureSection(ClipmapVirtualTexture vt)
    {
        _foldoutPhysical = EditorGUILayout.Foldout(_foldoutPhysical, "物理纹理预览", true, EditorStyles.foldoutHeader);
        if (!_foldoutPhysical) return;

        EditorGUI.indentLevel++;

        // 通过反射获取物理纹理
        var physField = typeof(ClipmapVirtualTexture).GetField("_physical",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (physField == null)
        {
            EditorGUILayout.HelpBox("无法访问物理纹理字段 _physical。", MessageType.Warning);
            EditorGUI.indentLevel--;
            return;
        }

        var physical = physField.GetValue(vt) as VTPhysicalTexture;
        if (physical == null || physical.rts == null || physical.rts.Length == 0)
        {
            EditorGUILayout.HelpBox("物理纹理尚未初始化。", MessageType.Info);
            EditorGUI.indentLevel--;
            return;
        }

        var sourceRT = physical.rts[0];
        if (sourceRT == null)
        {
            EditorGUILayout.HelpBox("物理纹理 RenderTexture 为空。", MessageType.Warning);
            EditorGUI.indentLevel--;
            return;
        }

        // 显示物理纹理基本信息
        EditorGUILayout.LabelField("纹理尺寸", $"{physical.realWidth} × {physical.realHeight}");
        EditorGUILayout.LabelField("Tile 网格", $"{physical.tileCountX} × {physical.tileCountY}");
        EditorGUILayout.LabelField("Slice 数量", physical.depth.ToString());
        EditorGUILayout.LabelField("Tile 像素大小", $"{physical.tilePixelSize} (含 border {physical.borderPadding}×2)");

        // Slice 选择
        _physicalSliceIndex = EditorGUILayout.IntSlider("Slice 索引", _physicalSliceIndex, 0, Mathf.Max(0, physical.depth - 1));

        // 预览尺寸
        _physicalPreviewSize = EditorGUILayout.IntSlider("预览尺寸", _physicalPreviewSize, 128, 512);

        // 渲染预览
        EnsureSliceBlitMaterial();
        if (_sliceBlitMaterial != null)
        {
            EnsurePreviewRT(ref _physicalPreviewRT, _physicalPreviewSize, _physicalPreviewSize, "PhysicalPreviewRT");

            // 使用 CommandBuffer 进行安全的 Blit
            SafeBlit(sourceRT, _physicalPreviewRT, _sliceBlitMaterial, _physicalSliceIndex);

            // 在 Inspector 中绘制预览图
            GUILayout.Space(4);
            Rect previewRect = GUILayoutUtility.GetRect(_physicalPreviewSize, _physicalPreviewSize,
                GUILayout.ExpandWidth(false));
            if (Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawPreviewTexture(previewRect, _physicalPreviewRT);
                DrawTileGrid(previewRect, physical.tileCountX, physical.tileCountY);
            }
        }
        else
        {
            EditorGUILayout.HelpBox("找不到 Hidden/VT/SliceBlit Shader，无法预览物理纹理。", MessageType.Warning);
        }

        EditorGUI.indentLevel--;
    }

    // ==================== 间接表预览 ====================

    private void DrawIndirectionTextureSection(ClipmapVirtualTexture vt)
    {
        _foldoutIndirection = EditorGUILayout.Foldout(_foldoutIndirection, "间接表预览", true, EditorStyles.foldoutHeader);
        if (!_foldoutIndirection) return;

        EditorGUI.indentLevel++;

        var indField = typeof(ClipmapVirtualTexture).GetField("_indirection",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (indField == null)
        {
            EditorGUILayout.HelpBox("无法访问间接表字段 _indirection。", MessageType.Warning);
            EditorGUI.indentLevel--;
            return;
        }

        var indirection = indField.GetValue(vt) as VTIndirectionTexture;
        if (indirection == null || indirection.texture == null)
        {
            EditorGUILayout.HelpBox("间接表尚未初始化。", MessageType.Info);
            EditorGUI.indentLevel--;
            return;
        }

        // 显示间接表基本信息
        EditorGUILayout.LabelField("分辨率", $"{indirection.pagePerLayer} × {indirection.pagePerLayer}");
        EditorGUILayout.LabelField("层数", indirection.layerCount.ToString());

        // Layer 选择
        _indirectionLayerIndex = EditorGUILayout.IntSlider("Layer 索引", _indirectionLayerIndex, 0, Mathf.Max(0, indirection.layerCount - 1));

        // 预览尺寸
        _indirectionPreviewSize = EditorGUILayout.IntSlider("预览尺寸", _indirectionPreviewSize, 128, 512);

        // 渲染预览
        EnsureIndirectionBlitMaterial();
        if (_indirectionSliceBlitMaterial != null)
        {
            EnsurePreviewRT(ref _indirectionPreviewRT, _indirectionPreviewSize, _indirectionPreviewSize, "IndirectionPreviewRT");

            // 间接表是 Texture2DArray（非 RenderTexture），使用 material.SetTexture + Blit
            SafeBlit(indirection.texture, _indirectionPreviewRT, _indirectionSliceBlitMaterial, _indirectionLayerIndex);

            GUILayout.Space(4);
            Rect previewRect = GUILayoutUtility.GetRect(_indirectionPreviewSize, _indirectionPreviewSize,
                GUILayout.ExpandWidth(false));
            if (Event.current.type == EventType.Repaint)
            {
                EditorGUI.DrawPreviewTexture(previewRect, _indirectionPreviewRT);
                DrawTileGrid(previewRect, indirection.pagePerLayer, indirection.pagePerLayer);
            }
        }
        else
        {
            EditorGUILayout.HelpBox("找不到 Hidden/VT/IndirectionViz Shader，无法预览间接表。", MessageType.Warning);
        }

        // 显示当前层的映射详情
        if (indirection.pagePerLayer <= 16)
        {
            EditorGUILayout.Space(4);
            if (GUILayout.Button("打印当前层映射详情到 Console"))
            {
                PrintIndirectionLayerDetail(indirection, _indirectionLayerIndex);
            }
        }

        EditorGUI.indentLevel--;
    }

    // ==================== 工具方法 ====================

    /// <summary>
    /// 安全地执行 Blit 操作，使用 CommandBuffer + DrawMesh 避免破坏 GUI 状态。
    /// 不使用 cmd.Blit 是因为它对 Texture2DArray 源纹理的 _MainTex 绑定可能不兼容。
    /// </summary>
    private static Mesh _blitQuad;
    private void SafeBlit(Texture source, RenderTexture dest, Material mat, int sliceIndex)
    {
        if (source == null || dest == null || mat == null) return;

        // 确保全屏四边形存在
        if (_blitQuad == null)
        {
            _blitQuad = new Mesh();
            _blitQuad.name = "VTEditor_BlitQuad";
            _blitQuad.vertices = new Vector3[]
            {
                new Vector3(-1f, -1f, 0f),
                new Vector3(-1f,  1f, 0f),
                new Vector3( 1f,  1f, 0f),
                new Vector3( 1f, -1f, 0f)
            };
            _blitQuad.uv = new Vector2[]
            {
                new Vector2(0f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
                new Vector2(1f, 0f)
            };
            _blitQuad.triangles = new int[] { 0, 1, 2, 0, 2, 3 };
            _blitQuad.UploadMeshData(false);
        }

        mat.SetTexture("_MainTex", source);
        mat.SetFloat("_SliceIndex", sliceIndex);

        var cmd = new CommandBuffer();
        cmd.name = "VTEditor_Blit";
        cmd.SetRenderTarget(dest);
        cmd.ClearRenderTarget(false, true, Color.black);
        cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
        cmd.DrawMesh(_blitQuad, Matrix4x4.identity, mat);
        Graphics.ExecuteCommandBuffer(cmd);
        cmd.Release();
    }

    private void EnsureSliceBlitMaterial()
    {
        if (_sliceBlitMaterial != null) return;

        Shader shader = Shader.Find("Hidden/VT/SliceBlit");
        if (shader == null)
        {
            Debug.LogWarning("[ClipmapVTEditor] 找不到 Hidden/VT/SliceBlit Shader，请确保 VTSliceBlit.shader 已添加到项目中。");
            return;
        }

        _sliceBlitMaterial = new Material(shader);
        _sliceBlitMaterial.hideFlags = HideFlags.HideAndDontSave;
    }

    private void EnsureIndirectionBlitMaterial()
    {
        if (_indirectionSliceBlitMaterial != null) return;

        Shader shader = Shader.Find("Hidden/VT/IndirectionViz");
        if (shader == null)
        {
            Debug.LogWarning("[ClipmapVTEditor] 找不到 Hidden/VT/IndirectionViz Shader，请确保 VTIndirectionViz.shader 已添加到项目中。");
            return;
        }

        _indirectionSliceBlitMaterial = new Material(shader);
        _indirectionSliceBlitMaterial.hideFlags = HideFlags.HideAndDontSave;
    }

    private void EnsurePreviewRT(ref RenderTexture rt, int width, int height, string name)
    {
        if (rt != null && (rt.width != width || rt.height != height))
        {
            SafeDestroyRT(ref rt);
        }

        if (rt == null)
        {
            rt = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32);
            rt.name = name;
            rt.filterMode = FilterMode.Point;
            rt.Create();
        }
    }

    private void DrawTileGrid(Rect previewRect, int countX, int countY)
    {
        if (countX <= 0 || countY <= 0) return;

        Color gridColor = new Color(1f, 1f, 1f, 0.2f);
        Handles.color = gridColor;

        float cellW = previewRect.width / countX;
        float cellH = previewRect.height / countY;

        for (int x = 1; x < countX; x++)
        {
            float px = previewRect.x + x * cellW;
            Handles.DrawLine(
                new Vector3(px, previewRect.y, 0),
                new Vector3(px, previewRect.yMax, 0));
        }

        for (int y = 1; y < countY; y++)
        {
            float py = previewRect.y + y * cellH;
            Handles.DrawLine(
                new Vector3(previewRect.x, py, 0),
                new Vector3(previewRect.xMax, py, 0));
        }

        Handles.color = new Color(1f, 1f, 1f, 0.5f);
        Handles.DrawLine(new Vector3(previewRect.x, previewRect.y, 0), new Vector3(previewRect.xMax, previewRect.y, 0));
        Handles.DrawLine(new Vector3(previewRect.xMax, previewRect.y, 0), new Vector3(previewRect.xMax, previewRect.yMax, 0));
        Handles.DrawLine(new Vector3(previewRect.xMax, previewRect.yMax, 0), new Vector3(previewRect.x, previewRect.yMax, 0));
        Handles.DrawLine(new Vector3(previewRect.x, previewRect.yMax, 0), new Vector3(previewRect.x, previewRect.y, 0));
    }

    private void PrintIndirectionLayerDetail(VTIndirectionTexture indirection, int layerIndex)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"[间接表] Layer {layerIndex} 映射详情 ({indirection.pagePerLayer}×{indirection.pagePerLayer}):");

        int validCount = 0;
        for (int y = indirection.pagePerLayer - 1; y >= 0; y--)
        {
            sb.Append($"  Y{y:D2}: ");
            for (int x = 0; x < indirection.pagePerLayer; x++)
            {
                var data = indirection.GetPageMappingData(layerIndex, x, y);
                if (data.r == 0 && data.g == 0 && data.b == 0 && data.a == 0)
                {
                    sb.Append("[----] ");
                }
                else
                {
                    sb.Append($"[{data.r:D2},{data.g:D2},d{data.a}] ");
                    validCount++;
                }
            }
            sb.AppendLine();
        }
        sb.AppendLine($"  有效映射数: {validCount}/{indirection.pagePerLayer * indirection.pagePerLayer}");

        Debug.Log(sb.ToString());
    }
}