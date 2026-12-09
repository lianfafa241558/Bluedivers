using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FPSGame.EditorExt
{

/// <summary>
/// 着色器引用查询窗口：指定一个着色器，列出 Assets 下所有使用它的材质资产。
/// 建索引时遍历全部材质，按材质实际指向的 Shader 对象建立「着色器键 → 材质路径」反查表，
/// 所以 Shader Graph 生成着色器、内置着色器、模型内嵌材质都能查到；换着色器查询是秒级的。
/// 索引只在首次查询 / 资产变动后的首次查询时重建，带可取消进度条。
/// 不覆盖：运行时改写的 shader、没有存成资产的场景内材质实例。
/// </summary>
public class ShaderUsageFinder : EditorWindow
{
    // ========== 常量 ==========

    private const string MaterialExtension = ".mat";

    // ========== 查询条件 ==========

    /// <summary>当前查询的着色器</summary>
    private Shader _shader;

    /// <summary>跟随 Project / Hierarchy 的选中项自动切换着色器（选中材质时取其 shader）</summary>
    private bool _followSelection = true;

    /// <summary>材质名 / 路径筛选（不区分大小写）</summary>
    private string _filter = "";

    /// <summary>结果行是否显示材质预览图</summary>
    private bool _showPreview = true;

    // ========== 索引状态 ==========

    private bool _indexBuilt;
    private bool _indexStale;
    private bool _indexCancelled;
    private int _indexedMaterialCount;
    private float _indexBuildSeconds;

    /// <summary>着色器键（资产路径 + shader.name）→ 使用它的材质资产路径</summary>
    private Dictionary<string, List<string>> _shaderMaterials = new();

    /// <summary>查询中 / 建索引中的重入锁：进度条会派发编辑器事件，重入会读到半成品索引</summary>
    private bool _searching;
    private bool _indexBuilding;

    // ========== 查询结果 ==========

    private sealed class UsageEntry
    {
        public Material Target;
        public string AssetPath;
        public string Title;
        public string Key;

        /// <summary>异步生成完成后缓存的材质预览图</summary>
        public Texture2D Preview;
    }

    private readonly List<UsageEntry> _hits = new();
    private Vector2 _scroll;
    private string _selectedKey;
    private bool _dirtyQuery = true;
    private int _candidateCount;

    // ========== 窗口入口 ==========

    [MenuItem("Tools/着色器引用查询")]
    private static void Open()
    {
        var window = GetWindow<ShaderUsageFinder>("着色器引用查询");
        window.minSize = new Vector2(760, 460);
        window.Show();
    }

    private void OnEnable()
    {
        EditorApplication.projectChanged += MarkIndexStale;
        _searching = false;
        _indexBuilding = false;
        _dirtyQuery = true;
    }

    private void OnDisable()
    {
        EditorApplication.projectChanged -= MarkIndexStale;
    }

    /// <summary>资产变动：索引过期，下次查询时重建</summary>
    private void MarkIndexStale()
    {
        if (_indexBuilt) _indexStale = true;
    }

    private void OnSelectionChange()
    {
        if (!_followSelection) return;

        Shader shader = FindShaderInSelection();
        if (shader == null || shader == _shader) return;

        SetShader(shader);
        Repaint();
    }

    /// <summary>选中 Shader 取它本身；选中 Material 则取它当前使用的 Shader</summary>
    private static Shader FindShaderInSelection()
    {
        Object[] objects = Selection.objects;
        for (int i = 0; i < objects.Length; i++)
        {
            if (objects[i] is Shader shader) return shader;
            if (objects[i] is Material material && material.shader != null) return material.shader;
        }
        return null;
    }

    private void SetShader(Shader shader)
    {
        if (_shader == shader) return;
        _shader = shader;
        _selectedKey = null;
        _dirtyQuery = true;
        Repaint();
    }

    // ========== 界面 ==========

    private void OnGUI()
    {
        DrawConditionRow();
        DrawScopeRow();

        // 条件变化后在本次 OnGUI 内立刻查询，保证 Layout 与 Repaint 用同一份结果
        if (_dirtyQuery)
        {
            _dirtyQuery = false;
            RunSearch();
        }

        DrawSummary();
        DrawResults();
    }

    /// <summary>第一行：着色器选择 + 取当前选中 + 跟随选择</summary>
    private void DrawConditionRow()
    {
        using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
        {
            EditorGUILayout.LabelField("着色器", EditorStyles.label, GUILayout.Width(44));

            EditorGUI.BeginChangeCheck();
            Shader shader = (Shader)EditorGUILayout.ObjectField(_shader, typeof(Shader), false, GUILayout.Width(240));
            if (EditorGUI.EndChangeCheck()) SetShader(shader);

            if (GUILayout.Button("取当前选中", EditorStyles.toolbarButton, GUILayout.Width(88)))
            {
                SetShader(FindShaderInSelection());
            }

            EditorGUI.BeginChangeCheck();
            _followSelection = GUILayout.Toggle(_followSelection, " 跟随选择", EditorStyles.toolbarButton, GUILayout.Width(82));
            if (EditorGUI.EndChangeCheck() && _followSelection) SetShader(FindShaderInSelection());

            GUILayout.FlexibleSpace();

            string shaderPath = _shader == null ? "" : AssetDatabase.GetAssetPath(_shader);
            EditorGUILayout.LabelField(string.IsNullOrEmpty(shaderPath) ? "—" : shaderPath,
                EditorStyles.miniLabel, GUILayout.Width(320));
        }
    }

    /// <summary>第二行：材质筛选 + 刷新 + 重建索引 + 索引状态</summary>
    private void DrawScopeRow()
    {
        using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
        {
            EditorGUILayout.LabelField("筛选", EditorStyles.label, GUILayout.Width(30));

            EditorGUI.BeginChangeCheck();
            _filter = EditorGUILayout.TextField(_filter, EditorStyles.toolbarTextField, GUILayout.Width(220));
            if (EditorGUI.EndChangeCheck()) _dirtyQuery = true;

            EditorGUI.BeginChangeCheck();
            _showPreview = GUILayout.Toggle(_showPreview, " 预览图", EditorStyles.toolbarButton, GUILayout.Width(70));
            if (EditorGUI.EndChangeCheck()) Repaint();

            if (GUILayout.Button("刷新", EditorStyles.toolbarButton, GUILayout.Width(50))) _dirtyQuery = true;

            if (GUILayout.Button("重建索引", EditorStyles.toolbarButton, GUILayout.Width(70)))
            {
                BuildIndex();
                _dirtyQuery = true;
            }

            GUILayout.FlexibleSpace();

            string indexText = _indexBuilt
                ? $"索引：{_indexedMaterialCount} 个材质 / {_indexBuildSeconds:F1}s" + (_indexCancelled ? "（已取消，不完整）" : "")
                : "索引：未建立";
            if (_indexStale) indexText += "　·　资产已变动，查询时重建";
            EditorGUILayout.LabelField(indexText, EditorStyles.miniLabel, GUILayout.Width(330));
        }
    }

    private void DrawSummary()
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.LabelField(_shader == null ? "未选择着色器" : $"共 {_hits.Count} 个材质",
                EditorStyles.boldLabel, GUILayout.Width(140));

            if (_shader != null)
            {
                var sb = new StringBuilder();
                sb.Append($"索引命中 {_candidateCount}");
                if (!string.IsNullOrEmpty(_filter)) sb.Append($"　筛选：“{_filter}”");
                EditorGUILayout.LabelField(sb.ToString(), EditorStyles.miniLabel);
            }

            GUILayout.FlexibleSpace();

            using (new EditorGUI.DisabledScope(_hits.Count == 0))
            {
                if (GUILayout.Button("复制结果", EditorStyles.miniButton, GUILayout.Width(70))) CopyReport();
            }
        }
    }

    private void DrawResults()
    {
        if (_shader == null)
        {
            EditorGUILayout.HelpBox(
                "指定一个着色器即可列出所有使用它的材质。\n" +
                "· 在 Project 选中 .shader / .shadergraph（或选中一个材质）→ 点「取当前选中」，也可把着色器拖进输入框。\n" +
                "· 首次查询扫描 Assets 下全部材质建立索引，之后切换着色器是秒级；资产变动后自动重建。\n" +
                "· 点击结果行选中并定位材质；双击在 Inspector 中打开。\n" +
                "· 只统计资产里材质实际指向的 Shader，不含运行时改 shader 与未存成资产的材质实例。",
                MessageType.Info);
            return;
        }

        if (_hits.Count == 0)
        {
            string message = _indexCancelled
                ? "索引建立时被取消，结果不完整。点「重建索引」后重试。"
                : string.IsNullOrEmpty(_filter)
                    ? "没有找到使用这个着色器的材质资产。"
                    : "没有匹配的材质，试试清空筛选。";
            EditorGUILayout.HelpBox(message, MessageType.Info);
            return;
        }

        EditorGUILayout.LabelField($"材质（{_hits.Count}）", EditorStyles.boldLabel);
        _scroll = EditorGUILayout.BeginScrollView(_scroll, GUI.skin.box, GUILayout.ExpandHeight(true));
        for (int i = 0; i < _hits.Count; i++) DrawHitRow(_hits[i]);
        EditorGUILayout.EndScrollView();
    }

    /// <summary>绘制单条结果行（左侧材质预览 + 名称 / 路径），支持单击选中、双击打开</summary>
    private void DrawHitRow(UsageEntry entry)
    {
        const float lineHeight = 17f;
        const float previewSize = 36f;
        const float padding = 4f;

        Rect row = EditorGUILayout.GetControlRect(GUILayout.Height(_showPreview ? previewSize + 6f : lineHeight * 2f));
        bool selected = entry.Key == _selectedKey;
        bool hovered = row.Contains(Event.current.mousePosition);

        if (Event.current.type == EventType.Repaint)
        {
            if (selected) EditorGUI.DrawRect(row, new Color(0.24f, 0.48f, 0.9f, 0.35f));
            else if (hovered) EditorGUI.DrawRect(row, new Color(1f, 1f, 1f, 0.06f));
        }

        float textX = row.x + padding;
        if (_showPreview)
        {
            var previewRect = new Rect(row.x + padding, row.y + 3f, previewSize, previewSize);
            Texture preview = GetPreview(entry);
            if (preview != null) GUI.DrawTexture(previewRect, preview, ScaleMode.ScaleToFit);
            else GUI.Box(previewRect, GUIContent.none);
            textX = previewRect.xMax + padding + 2f;
        }

        float textWidth = row.width - (textX - row.x) - padding;
        var titleRect = new Rect(textX, row.y + 1f, textWidth, lineHeight);
        var subRect = new Rect(textX, row.y + lineHeight, textWidth, lineHeight);
        GUI.Label(titleRect, entry.Title, EditorStyles.label);
        GUI.Label(subRect, entry.AssetPath, EditorStyles.miniLabel);

        EditorGUIUtility.AddCursorRect(row, MouseCursor.Link);

        if (Event.current.type == EventType.MouseDown && Event.current.clickCount > 0 && hovered)
        {
            _selectedKey = entry.Key;
            if (entry.Target != null)
            {
                Selection.activeObject = entry.Target;
                EditorGUIUtility.PingObject(entry.Target);
                if (Event.current.clickCount > 1) AssetDatabase.OpenAsset(entry.Target);
            }
            Event.current.Use();
            Repaint();
        }
    }

    /// <summary>取材质预览图：首次异步生成，未就绪时回退到资产图标并触发重绘</summary>
    private Texture GetPreview(UsageEntry entry)
    {
        if (entry.Target == null) return null;

        if (entry.Preview == null)
        {
            entry.Preview = AssetPreview.GetAssetPreview(entry.Target);
            if (entry.Preview == null && AssetPreview.IsLoadingAssetPreview(entry.Target.GetInstanceID()))
            {
                Repaint();
            }
        }

        return entry.Preview != null ? entry.Preview : AssetDatabase.GetCachedIcon(entry.AssetPath);
    }

    // ========== 查询 ==========

    private void RunSearch()
    {
        if (_searching || _indexBuilding) return;
        _searching = true;
        try
        {
            RunSearchInternal();
        }
        finally
        {
            _searching = false;
        }
    }

    private void RunSearchInternal()
    {
        _hits.Clear();
        _candidateCount = 0;

        if (_shader == null) return;

        EnsureIndex();

        string key = GetShaderKey(_shader);
        if (key == null || !_shaderMaterials.TryGetValue(key, out List<string> paths)) return;

        _candidateCount = paths.Count;
        string filter = string.IsNullOrEmpty(_filter) ? "" : _filter.Trim();

        for (int i = 0; i < paths.Count; i++)
        {
            string path = paths[i];
            if (filter.Length > 0
                && path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                && Path.GetFileName(path).IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            Material material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null) continue;

            _hits.Add(new UsageEntry
            {
                Target = material,
                AssetPath = path,
                Title = material.name,
                Key = path,
            });
        }
    }

    // ========== 索引 ==========

    private void EnsureIndex()
    {
        if (_indexBuilt && !_indexStale) return;
        BuildIndex();
    }

    /// <summary>
    /// 遍历 Assets 下全部材质，按「材质实际指向的 Shader」建反查表。
    /// 索引建在局部字典里，最后一次性替换字段，避免进度条派发事件期间被重入查询读到半成品。
    /// </summary>
    private void BuildIndex()
    {
        if (_indexBuilding) return;
        _indexBuilding = true;

        var stopwatch = Stopwatch.StartNew();
        var shaderMaterials = new Dictionary<string, List<string>>();
        string[] guids = AssetDatabase.FindAssets("t:Material");
        int indexed = 0;
        bool cancelled = false;

        try
        {
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (!path.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                if (!path.EndsWith(MaterialExtension, StringComparison.OrdinalIgnoreCase)) continue;

                if (EditorUtility.DisplayCancelableProgressBar("着色器引用查询 · 建立索引",
                        $"({i + 1}/{guids.Length}) {path}", i / (float)guids.Length))
                {
                    cancelled = true;
                    break;
                }

                indexed++;
                Material material = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (material == null) continue;

                string key = GetShaderKey(material.shader);
                if (key == null) continue;

                AddReference(shaderMaterials, key, path);
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            _indexBuilding = false;
        }

        _shaderMaterials = shaderMaterials;
        _indexedMaterialCount = indexed;
        _indexBuildSeconds = (float)stopwatch.Elapsed.TotalSeconds;
        _indexCancelled = cancelled;
        _indexBuilt = true;
        _indexStale = false;
    }

    /// <summary>用 Shader 资产路径 + name 做键：内置着色器共用一个路径，靠 name 区分</summary>
    private static string GetShaderKey(Shader shader)
    {
        if (shader == null) return null;

        string path = AssetDatabase.GetAssetPath(shader);
        if (string.IsNullOrEmpty(path)) path = "<runtime>";
        return path + "|" + shader.name;
    }

    private static void AddReference(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out List<string> list))
        {
            list = new List<string>();
            map[key] = list;
        }

        if (!list.Contains(value)) list.Add(value);
    }

    // ========== 报告 ==========

    private void CopyReport()
    {
        var builder = new StringBuilder();
        builder.AppendLine($"着色器：{_shader.name}　路径：{AssetDatabase.GetAssetPath(_shader)}");
        builder.AppendLine($"共 {_hits.Count} 个材质（索引命中 {_candidateCount}）");

        for (int i = 0; i < _hits.Count; i++) builder.AppendLine(_hits[i].AssetPath);

        string report = builder.ToString();
        EditorGUIUtility.systemCopyBuffer = report;
        UnityEngine.Debug.Log(report);
    }
}
}
