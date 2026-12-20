using FPSGame.Data;
using FPSGame.Effect;
using UnityEditor;
using UnityEngine;

namespace FPSGame.EditorExt
{

/// <summary>
/// ApplayMapTextureVariant 检视器：在组件字段下方直接展开引用到的 EnemyTextureVariant_SO 内容并允许编辑。
/// 编辑会写回该 SO 资产本身，与在 Inspector 里直接选中 SO 修改等价。
/// </summary>
[CustomEditor(typeof(ApplayMapTextureVariant))]
public class ApplayMapTextureVariantEditor : Editor
{
    private static bool s_saveScheduled;

    private SerializedProperty _dataProp;
    private Editor _dataEditor;
    private EnemyTextureVariant_SO _cachedData;

    private void OnEnable()
    {
        _dataProp = serializedObject.FindProperty("data");
    }

    private void OnDisable()
    {
        DestroyDataEditor();
    }

    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        EditorGUILayout.PropertyField(_dataProp, new GUIContent("纹理变体数据"));
        serializedObject.ApplyModifiedProperties();

        var data = _dataProp.objectReferenceValue as EnemyTextureVariant_SO;
        if (data == null)
        {
            DestroyDataEditor();
            EditorGUILayout.HelpBox("未指定 EnemyTextureVariant_SO，组件运行时不会应用任何纹理变体。", MessageType.Info);
            return;
        }

        EditorGUILayout.Space(6);
        EditorGUILayout.BeginVertical(EditorStyles.helpBox);
        EditorGUILayout.LabelField($"引用 SO 内容（修改会直接写入资产 {data.name}）", EditorStyles.boldLabel);

        if (_dataEditor == null || _cachedData != data)
        {
            DestroyDataEditor();
            _dataEditor = CreateEditor(data);
            _cachedData = data;
        }

        EditorGUI.BeginChangeCheck();
        _dataEditor.OnInspectorGUI();
        if (EditorGUI.EndChangeCheck())
        {
            if (_dataEditor.serializedObject.hasModifiedProperties)
                _dataEditor.serializedObject.ApplyModifiedProperties();
            EditorUtility.SetDirty(data);
            ScheduleSave();
        }

        EditorGUILayout.EndVertical();
    }

    private void DestroyDataEditor()
    {
        if (_dataEditor != null)
            DestroyImmediate(_dataEditor);
        _dataEditor = null;
        _cachedData = null;
    }

    /// <summary>合并同一帧内的多次改动，避免拖动数值时每帧落盘</summary>
    private static void ScheduleSave()
    {
        if (s_saveScheduled) return;
        s_saveScheduled = true;
        EditorApplication.delayCall += () =>
        {
            s_saveScheduled = false;
            AssetDatabase.SaveAssets();
        };
    }
}
}
