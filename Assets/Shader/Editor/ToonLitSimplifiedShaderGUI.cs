// 文件名: ToonLitSimplifiedShaderGUI.cs
// 放置位置: Assets/Shader/Editor

using UnityEditor;
using UnityEngine;

/// <summary>
/// ToonLit/ToonLit_Simplified 的自定义材质检视器。
/// 按功能折叠展示属性；「使用XXX」开关未勾选时只显示开关本身，勾选后才显示关联参数。
/// </summary>
public class ToonLitSimplifiedShaderGUI : ShaderGUI
{
    private MaterialEditor _materialEditor;
    private MaterialProperty[] _properties;

    // 以下「显示XXX」仅用于检视器控制分组显隐，不写入材质也不对应 shader 属性
    private bool _useBaseColor = true;
    private bool _useHit = true;
    private bool _useLighting = true;
    private bool _useShadow = true;
    private bool _useOutline = true;

    private bool _showBaseColor;
    private bool _showDissolve = true;
    private bool _showHit;
    private bool _showEmission = true;
    private bool _showSpec = true;
    private bool _showOcclusion = true;
    private bool _showLighting;
    private bool _showShadow;
    private bool _showOutline;

    public override void OnGUI(MaterialEditor materialEditor, MaterialProperty[] properties)
    {
        _materialEditor = materialEditor;
        _properties = properties;

        materialEditor.serializedObject.Update();

        DrawBaseColor();
        DrawDissolve();
        DrawHit();
        DrawEmission();
        DrawSpec();
        DrawOcclusion();
        DrawLighting();
        DrawShadowMapping();
        DrawOutline();

        materialEditor.serializedObject.ApplyModifiedProperties();
    }

    private void DrawBaseColor()
    {
        if (!_useBaseColor)
        {
            _useBaseColor = EditorGUILayout.Toggle("显示基础", _useBaseColor);
            EditorGUILayout.Space(5);
            return;
        }

        _showBaseColor = EditorGUILayout.BeginFoldoutHeaderGroup(_showBaseColor, "基础");
        if (_showBaseColor)
        {
            EditorGUI.indentLevel++;
            _useBaseColor = EditorGUILayout.Toggle("显示基础", _useBaseColor);
            _materialEditor.TextureProperty(Find("_BaseMap"), "颜色贴图");
            DrawProperty("_BaseColor", "颜色");
            DrawProperty("_BaseScale", "颜色系数");
            DrawProperty("_BlendingScale", "混合程度");
            DrawProperty("_UseUV1", "使用UV1作为混合");
            _materialEditor.TextureProperty(Find("_BlendingMap"), "混合纹理");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawDissolve()
    {
        if (!IsToggleOn("_UseAlphaClipping"))
        {
            DrawProperty("_UseAlphaClipping", "使用溶解");
            EditorGUILayout.Space(5);
            return;
        }

        _showDissolve = EditorGUILayout.BeginFoldoutHeaderGroup(_showDissolve, "溶解");
        if (_showDissolve)
        {
            EditorGUI.indentLevel++;
            DrawProperty("_UseAlphaClipping", "使用溶解");
            DrawProperty("_UseAlphaUV", "使用UV进行溶解");
            _materialEditor.TexturePropertySingleLine(
                new GUIContent("溶解贴图", "溶解贴图"),
                Find("_AlphaMap"),
                Find("_EdgeColor"));
            DrawDissolveValue();
            DrawProperty("_EdgeWidth", "边缘宽度");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawDissolveValue()
    {
        MaterialProperty dissolveValue = Find("_DissolveValue");
        Color color = dissolveValue.colorValue;
        EditorGUI.BeginChangeCheck();
        float dissolve = EditorGUILayout.Slider("溶解系数", color.r, 0f, 1f);
        if (EditorGUI.EndChangeCheck())
        {
            color.r = dissolve;
            dissolveValue.colorValue = color;
        }
    }

    private void DrawHit()
    {
        if (!_useHit)
        {
            _useHit = EditorGUILayout.Toggle("显示击中效果", _useHit);
            EditorGUILayout.Space(5);
            return;
        }

        _showHit = EditorGUILayout.BeginFoldoutHeaderGroup(_showHit, "击中效果");
        if (_showHit)
        {
            EditorGUI.indentLevel++;
            _useHit = EditorGUILayout.Toggle("显示击中效果", _useHit);
            DrawProperty("_HitColor", "击中颜色");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawEmission()
    {
        if (!IsToggleOn("_UseEmission"))
        {
            DrawProperty("_UseEmission", "使用自发光");
            EditorGUILayout.Space(5);
            return;
        }

        _showEmission = EditorGUILayout.BeginFoldoutHeaderGroup(_showEmission, "自发光");
        if (_showEmission)
        {
            EditorGUI.indentLevel++;
            DrawProperty("_UseEmission", "使用自发光");
            DrawProperty("_EmissionMaskAddite", "使用每个通道作为蒙版");
            if (IsToggleOn("_EmissionMaskAddite"))
            {
                DrawProperty("_EmissionMapChannelMask", "自发光贴图通道");
            }

            DrawProperty("_EmissionMulByBaseColor", "根据原颜色发光");
            DrawProperty("_EmissionScale", "发光系数");
            _materialEditor.TexturePropertySingleLine(
                new GUIContent("自发光贴图", "自发光贴图"),
                Find("_EmissionMap"),
                Find("_EmissionColor"));
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawSpec()
    {
        if (!IsToggleOn("_UseSpecular"))
        {
            DrawProperty("_UseSpecular", "使用镜面反射");
            EditorGUILayout.Space(5);
            return;
        }

        _showSpec = EditorGUILayout.BeginFoldoutHeaderGroup(_showSpec, "镜面反射");
        if (_showSpec)
        {
            EditorGUI.indentLevel++;
            DrawProperty("_UseSpecular", "使用镜面反射");
            DrawProperty("_SpecularMulByBaseColor", "根据原颜色反光");
            _materialEditor.TexturePropertySingleLine(
                new GUIContent("高光切线和强度贴图", "高光贴图"),
                Find("_SpecularMap"),
                Find("_SpecularColor"));
            EditorGUILayout.HelpBox("RG为切线xy强度，a为遮罩", MessageType.Info);
            DrawProperty("_Smoothness", "平滑度");
            DrawProperty("_SpecularSoftness", "反射柔化");
            DrawProperty("_SpecularOffest", "反射偏移");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawOcclusion()
    {
        if (!IsToggleOn("_UseOcclusion"))
        {
            DrawProperty("_UseOcclusion", "使用遮挡");
            EditorGUILayout.Space(5);
            return;
        }

        _showOcclusion = EditorGUILayout.BeginFoldoutHeaderGroup(_showOcclusion, "遮挡");
        if (_showOcclusion)
        {
            EditorGUI.indentLevel++;
            DrawProperty("_UseOcclusion", "使用遮挡");
            _materialEditor.TexturePropertySingleLine(
                new GUIContent("遮挡贴图", "_OcclusionMap"),
                Find("_OcclusionMap"),
                Find("_OcclusionStrength"));
            DrawProperty("_OcclusionMapChannelMask", "遮挡贴图通道");
            DrawProperty("_OcclusionRemapStart", "遮罩起点");
            DrawProperty("_OcclusionRemapEnd", "遮罩终点");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawLighting()
    {
        if (!_useLighting)
        {
            _useLighting = EditorGUILayout.Toggle("显示光照", _useLighting);
            EditorGUILayout.Space(5);
            return;
        }

        _showLighting = EditorGUILayout.BeginFoldoutHeaderGroup(_showLighting, "光照");
        if (_showLighting)
        {
            EditorGUI.indentLevel++;
            _useLighting = EditorGUILayout.Toggle("显示光照", _useLighting);
            DrawProperty("_IndirectLightMinColor", "最低颜色");
            DrawProperty("_FogMaxValue", "雾气系数");
            DrawProperty("_IndirectLightMultiplier", "间接光照系数");
            DrawProperty("_DirectLightMultiplier", "主光照系数");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawShadowMapping()
    {
        if (!_useShadow)
        {
            _useShadow = EditorGUILayout.Toggle("显示阴影", _useShadow);
            EditorGUILayout.Space(5);
            return;
        }

        _showShadow = EditorGUILayout.BeginFoldoutHeaderGroup(_showShadow, "阴影");
        if (_showShadow)
        {
            EditorGUI.indentLevel++;
            _useShadow = EditorGUILayout.Toggle("显示阴影", _useShadow);
            DrawProperty("_CelShadeMidPoint", "阴影切面的系数");
            DrawProperty("_CelShadeSoftness", "阴影切面的平滑程度");
            DrawProperty("_MainLightIgnoreCelShade", "主光忽略切面");
            DrawProperty("_AdditionalLightIgnoreCelShade", "额外光忽略切面");
            DrawProperty("_ReceiveShadowMappingAmount", "灯光阴影图系数");
            DrawProperty("_ReceiveShadowMappingPosOffset", "灯光阴影图偏移");
            DrawProperty("_ShadowMapColor", "背面光源系数");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawOutline()
    {
        if (!_useOutline)
        {
            _useOutline = EditorGUILayout.Toggle("显示描边", _useOutline);
            EditorGUILayout.Space(5);
            return;
        }

        _showOutline = EditorGUILayout.BeginFoldoutHeaderGroup(_showOutline, "描边");
        if (_showOutline)
        {
            EditorGUI.indentLevel++;
            _useOutline = EditorGUILayout.Toggle("显示描边", _useOutline);
            DrawProperty("_FixOutlineColor", "使用固定颜色而非乘数");
            DrawProperty("_UseAverNormal", "使用平均化法线");
            DrawProperty("_OutlineWidth", "描边宽度 (World Space)");
            DrawProperty("_OutlineColor", "描边颜色");
            DrawProperty("_OutlineZOffset", "描边偏移 (View Space)");
            EditorGUI.indentLevel--;
        }
        EditorGUILayout.EndFoldoutHeaderGroup();
        EditorGUILayout.Space(5);
    }

    private void DrawProperty(string propertyName, string label)
    {
        _materialEditor.ShaderProperty(Find(propertyName), label);
    }

    private bool IsToggleOn(string propertyName)
    {
        return Find(propertyName).floatValue > 0.5f;
    }

    private MaterialProperty Find(string propertyName)
    {
        return FindProperty(propertyName, _properties);
    }
}
