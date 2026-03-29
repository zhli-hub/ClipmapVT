using UnityEditor;
using UnityEngine;

/// <summary>
/// ClipmapPageLevelCalculator 的自定义 Inspector，
/// 在默认 Inspector 下方添加"强制全量更新"按钮。
/// </summary>
[CustomEditor(typeof(ClipmapPageLevelCalculator))]
public class ClipmapPageLevelCalculatorEditor : Editor
{
    public override void OnInspectorGUI()
    {
        // 绘制默认 Inspector
        DrawDefaultInspector();

        EditorGUILayout.Space(10);

        ClipmapPageLevelCalculator calculator = (ClipmapPageLevelCalculator)target;

        // 仅在运行时启用按钮
        GUI.enabled = true;

        if (GUILayout.Button("强制全量更新 Page Mip Level", GUILayout.Height(30)))
        {
            calculator.ForceFullUpdate();
        }

        EditorGUILayout.Space(5);

        if (GUILayout.Button("验证增量更新正确性", GUILayout.Height(30)))
        {
            calculator.VerifyIncrementalUpdate();
        }

        // if (!Application.isPlaying)
        // {
        //     EditorGUILayout.HelpBox("以上按钮仅在运行模式下可用。", MessageType.Info);
        // }
    }
}