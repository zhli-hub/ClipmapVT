using UnityEditor;
using UnityEngine;

/// <summary>
/// GeometryClipmapTerrain 的自定义 Inspector。
/// 提供重新初始化按钮、统计信息显示、高度图生成工具等。
/// </summary>
[CustomEditor(typeof(GeometryClipmapTerrain))]
public class GeometryClipmapTerrainEditor : Editor
{
    // 高度图生成参数
    private int _genHeightMapSize = 512;
    private float _genFrequency = 0.005f;
    private int _genOctaves = 6;
    private float _genPersistence = 0.5f;
    private float _genLacunarity = 2.0f;
    private bool _showHeightMapGen = false;

    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();

        GeometryClipmapTerrain terrain = (GeometryClipmapTerrain)target;

        EditorGUILayout.Space(10);

        // ─── 操作按钮 ───
        EditorGUILayout.LabelField("操作", EditorStyles.boldLabel);

        if (GUILayout.Button("重新初始化", GUILayout.Height(30)))
        {
            terrain.Reinitialize();
        }

        EditorGUILayout.Space(5);

        // ─── 统计信息 ───
        EditorGUILayout.LabelField("统计信息", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(terrain.GetStats(), MessageType.Info);

        EditorGUILayout.Space(10);

        // ─── 高度图生成工具 ───
        _showHeightMapGen = EditorGUILayout.Foldout(_showHeightMapGen, "高度图生成工具", true);
        if (_showHeightMapGen)
        {
            EditorGUI.indentLevel++;

            _genHeightMapSize = EditorGUILayout.IntPopup("分辨率",
                _genHeightMapSize,
                new string[] { "256", "512", "1024", "2048" },
                new int[] { 256, 512, 1024, 2048 });

            _genFrequency = EditorGUILayout.Slider("频率", _genFrequency, 0.001f, 0.05f);
            _genOctaves = EditorGUILayout.IntSlider("八度数", _genOctaves, 1, 8);
            _genPersistence = EditorGUILayout.Slider("持续度", _genPersistence, 0.1f, 0.9f);
            _genLacunarity = EditorGUILayout.Slider("间隙度", _genLacunarity, 1.0f, 4.0f);

            EditorGUILayout.Space(5);

            if (GUILayout.Button("生成 Perlin 噪声高度图", GUILayout.Height(25)))
            {
                GeneratePerlinHeightMap(terrain);
            }

            EditorGUILayout.HelpBox(
                "生成一张基于 Perlin 噪声的高度图并自动赋值给地形。\n" +
                "高度图将保存到 Assets/Textures/ 目录下。",
                MessageType.Info);

            EditorGUI.indentLevel--;
        }
    }

    /// <summary>
    /// 使用 Perlin 噪声生成高度图纹理。
    /// </summary>
    private void GeneratePerlinHeightMap(GeometryClipmapTerrain terrain)
    {
        int size = _genHeightMapSize;
        Texture2D tex = new Texture2D(size, size, TextureFormat.R16, false);
        tex.name = "ClipmapHeightMap";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        Color[] pixels = new Color[size * size];

        // 随机种子偏移
        float offsetX = Random.Range(0f, 10000f);
        float offsetZ = Random.Range(0f, 10000f);

        float maxH = float.MinValue;
        float minH = float.MaxValue;

        // 先计算原始高度值
        float[] heights = new float[size * size];
        for (int z = 0; z < size; z++)
        {
            for (int x = 0; x < size; x++)
            {
                float h = 0f;
                float amplitude = 1f;
                float frequency = _genFrequency;

                for (int oct = 0; oct < _genOctaves; oct++)
                {
                    float nx = (x + offsetX) * frequency;
                    float nz = (z + offsetZ) * frequency;
                    h += Mathf.PerlinNoise(nx, nz) * amplitude;

                    amplitude *= _genPersistence;
                    frequency *= _genLacunarity;
                }

                heights[x + z * size] = h;
                if (h > maxH) maxH = h;
                if (h < minH) minH = h;
            }
        }

        // 归一化到 [0, 1]
        float range = maxH - minH;
        if (range < 0.001f) range = 1f;

        for (int i = 0; i < heights.Length; i++)
        {
            float normalized = (heights[i] - minH) / range;
            // 应用平滑曲线，让地形更自然
            normalized = normalized * normalized * (3f - 2f * normalized);
            pixels[i] = new Color(normalized, 0f, 0f, 1f);
        }

        tex.SetPixels(pixels);
        tex.Apply();

        // 保存到 Assets
        string dir = "Assets/Textures";
        if (!AssetDatabase.IsValidFolder(dir))
        {
            AssetDatabase.CreateFolder("Assets", "Textures");
        }

        string path = $"{dir}/ClipmapHeightMap_{size}.asset";
        AssetDatabase.CreateAsset(tex, path);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        // 重新加载纹理并设置导入参数
        Texture2D savedTex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);

        // 赋值给地形
        terrain.heightMap = savedTex;
        EditorUtility.SetDirty(terrain);

        Debug.Log($"[GeometryClipmapTerrain] 高度图已生成并保存到: {path} ({size}x{size})");
    }
}
